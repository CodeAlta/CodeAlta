// The page's link to the canvases of plugins: what plugins declare, the instances that tabs show, and what plugins push to them.
import type { canvases, CanvasActionResponse, CanvasEvent, CanvasItem, CanvasOpenResponse } from "#neoastra";
import { createOrderedCalls } from "../orderedCalls";
import { pluginIconFiles } from "../pluginButtons/pluginIcons";
import type { CanvasRpcCarrier, CanvasRpcListener } from "./canvasRpc";

export type CanvasApi = Pick<typeof canvases, "list" | "open" | "visible" | "close" | "closeSpace" | "action" | "describe" | "watch" | "rpcOpen" | "rpcSend" | "rpcClose">;
type Timers = Readonly<{ set: (run: () => void, milliseconds: number) => unknown; clear: (timer: unknown) => void }>;

/** How long the page waits before it listens again after the host stopped telling. */
export const reconnectMilliseconds = 2000;
/** How many times a tab asks for its instance when the host turns the call away because too many are being served, and how long it waits before the second try. */
export const openAttempts = 6;
export const openRetryMilliseconds = 150;
/**
 * The most instances whose last events are kept for a tab that comes late, and whose close is kept for a window that is not ready: as many
 * as the host keeps instances, which is also the most closes it tells a page at once.
 */
export const retainedLimit = 64;
/** The most requests for a tab kept for a window that has not taken them yet: beyond it the oldest is let go. */
export const waitingOpenLimit = 16;

/** A plugin asks for a tab: the canvas, where, about what, and whether to bring it to the front. */
export type CanvasOpenRequest = Readonly<{
  pluginKey: string; canvasId: string; spaceId: string | null; projectId: string | null; sessionId: string | null; key: string | null;
  /** The id of the folder of the plugin package, or null for a built-in plugin. */
  plugin: string | null; focus: boolean; title: string | null; icon: string | null;
  /** `settings` when the canvas is the settings page of its plugin, which the window opens in Settings; absent for a tab. */
  placement?: "settings";
}>;

/** What happened to an instance a tab shows. `update` carries only what changed. */
export type CanvasInstanceEvent =
  | Readonly<{ kind: "update"; revision: number; html: string | null; title: string | null; statusText: string | null; actions: boolean | null; state: string | null;
    /** The module that draws the tab after a reload of the plugin: empty for none, null when the event does not say. */
    script: string | null; scriptProblem: string | null;
    /** How the tab lays out the content after a reload of the plugin: `fill`, empty for a document, null when the event does not say. */
    layout: "fill" | "" | null;
    /** The input the instance was opened with, as JSON, when the host says the instance whole; null when the event does not say, or there is none. */
    input: string | null }>
  | Readonly<{ kind: "state"; state: string }>
  | Readonly<{ kind: "closed" }>;

/**
 * A plugin closed an instance that no tab was listening to: the instance, and what names its tab. The tab is in a space that is not
 * shown, or has not asked for its instance yet.
 */
export type CanvasClosedInstance = Readonly<{
  instanceId: string; pluginKey: string; canvasId: string; spaceId: string | null; projectId: string | null; sessionId: string | null; key: string | null;
}>;

export type CanvasHub = ReturnType<typeof createCanvasHub>;

const text = (value: unknown, limit: number): value is string => typeof value === "string" && value.length > 0 && value.length <= limit && !/[\u0000-\u001f\u007f]/u.test(value);
const optional = (value: unknown, limit: number) => value === null || value === undefined || value === "" ? null : text(value, limit) ? value : undefined;

// What names an instance in an event: its plugin and its canvas, where it is and what it is about. Null when it is not well formed.
function readNamed(event: CanvasEvent) {
  if (!text(event.pluginKey, 512) || typeof event.canvasId !== "string" || !/^[A-Za-z0-9._-]{1,64}$/u.test(event.canvasId)) return null;
  const spaceId = optional(event.spaceId, 256), projectId = optional(event.projectId, 256), sessionId = optional(event.sessionId, 128), key = optional(event.key, 128);
  if (spaceId === undefined || projectId === undefined || sessionId === undefined || key === undefined) return null;
  return { pluginKey: event.pluginKey, canvasId: event.canvasId, spaceId, projectId, sessionId, key };
}

/** Reads an `open` event of the host as a request for a tab; anything that is not well formed is null. */
export function readOpenRequest(event: CanvasEvent): CanvasOpenRequest | null {
  const named = event.kind === "open" ? readNamed(event) : null;
  return named && { ...named, plugin: optional(event.package, 512) ?? null, focus: event.focus, title: optional(event.title, 200) ?? null, icon: optional(event.icon, 64) ?? null,
    ...event.placement === "settings" ? { placement: "settings" as const } : {} };
}

/** Reads from a `closed` event of the host which tab the instance had; null when the event does not name it well. */
export function readClosedInstance(event: CanvasEvent): CanvasClosedInstance | null {
  const named = event.kind === "closed" && text(event.instanceId, 256) ? readNamed(event) : null;
  return named && { instanceId: event.instanceId!, ...named };
}

/** Reads an event about an instance; null for what is not one or is not well formed. */
export function readInstanceEvent(event: CanvasEvent): { instanceId: string; event: CanvasInstanceEvent } | null {
  if (!text(event.instanceId, 256)) return null;
  const instanceId = event.instanceId;
  if (event.kind === "closed") return { instanceId, event: { kind: "closed" } };
  if (event.kind === "state") return text(event.state, 64) ? { instanceId, event: { kind: "state", state: event.state } } : null;
  if (event.kind !== "update" || typeof event.revision !== "number" || !Number.isSafeInteger(event.revision)) return null;
  // A fragment or a title that is not text, or is too large, is no update of it: the rest of the event stands.
  const html = typeof event.html === "string" && event.html.length <= 256 * 1024 ? event.html : null;
  const title = typeof event.title === "string" && event.title.length <= 200 ? event.title : null;
  const statusText = typeof event.statusText === "string" && event.statusText.length <= 200 ? event.statusText : null;
  return { instanceId, event: { kind: "update", revision: event.revision, html, title, statusText, actions: typeof event.actions === "boolean" ? event.actions : null,
    state: typeof event.state === "string" && event.state.length <= 64 ? event.state : null,
    script: typeof event.script === "string" && event.script.length <= 2048 ? event.script : null,
    scriptProblem: typeof event.scriptProblem === "string" && event.scriptProblem.length <= 600 ? event.scriptProblem : null,
    layout: event.layout === "fill" || event.layout === "" ? event.layout : null,
    input: typeof event.input === "string" && event.input.length <= 64 * 1024 ? event.input : null } };
}

// What the second update says wins; what it does not say stays.
function mergeUpdates(older: Extract<CanvasInstanceEvent, { kind: "update" }>, newer: Extract<CanvasInstanceEvent, { kind: "update" }>): Extract<CanvasInstanceEvent, { kind: "update" }> {
  return { kind: "update", revision: Math.max(older.revision, newer.revision), html: newer.html ?? older.html, title: newer.title ?? older.title,
    statusText: newer.statusText ?? older.statusText, actions: newer.actions ?? older.actions, state: newer.state ?? older.state,
    script: newer.script ?? older.script, scriptProblem: newer.scriptProblem ?? older.scriptProblem, layout: newer.layout ?? older.layout, input: newer.input ?? older.input };
}

/**
 * Keeps what the host says of the canvases. It lists the canvases of the plugins once it is connected and again each
 * time the host says plugins changed, hands the requests of plugins for a tab to the window, and gives the events of an
 * instance to the tab that shows it. Every call a tab makes goes through it, with the host epoch.
 */
export function createCanvasHub(api: CanvasApi, timers: Timers = { set: (run, milliseconds) => setTimeout(run, milliseconds), clear: timer => clearTimeout(timer as number) }) {
  let epoch: string | null = null;
  // Shown, hidden, shown again: the host keeps what it was told last, so the calls of an instance go in the order they were asked.
  const inOrder = createOrderedCalls();
  let catalog: readonly CanvasItem[] = [];
  let listing = 0;
  let version = 0;
  let onOpen: ((request: CanvasOpenRequest) => void) | null = null;
  let onClosed: ((closed: CanvasClosedInstance) => void) | null = null;
  // What the window has not taken yet, in the order it came: a tab that was asked for and then closed is not the same as one closed and then asked for.
  const waiting: (Readonly<{ open: CanvasOpenRequest }> | Readonly<{ closed: CanvasClosedInstance }>)[] = [];
  const catalogListeners = new Set<() => void>();
  const changeListeners = new Set<() => void>();
  const attached = new Map<string, Set<(event: CanvasInstanceEvent) => void>>();
  // The scripts that call their plugin: one connection at a time for an instance, and it hears only the frames of the instance.
  const rpcListeners = new Map<string, CanvasRpcListener>();
  // The last events of the instances nobody listens to yet: a tab attaches after its open call returned, and events may have come before.
  // Each is numbered as it comes, so that a tab is told only what came after it asked for its instance: what came before is older than the
  // answer of the host, whatever it says.
  const retained = new Map<string, { update: Extract<CanvasInstanceEvent, { kind: "update" }> | null; updateAt: number; last: CanvasInstanceEvent | null; lastAt: number }>();
  let arrivals = 0;

  function retain(instanceId: string, event: CanvasInstanceEvent) {
    const known = retained.get(instanceId) ?? { update: null, updateAt: 0, last: null, lastAt: 0 };
    retained.delete(instanceId); // The newest goes last.
    const at = ++arrivals;
    retained.set(instanceId, event.kind === "update"
      // An update that says the plugin is back makes the state that was kept moot.
      ? { update: known.update ? mergeUpdates(known.update, event) : event, updateAt: at, ...event.state === "ready" && known.last?.kind === "state" ? { last: null, lastAt: 0 } : { last: known.last, lastAt: known.lastAt } }
      // What waited for an instance that changed state or closed is moot, as it is for the host.
      : { update: null, updateAt: 0, last: event, lastAt: at });
    while (retained.size > retainedLimit) retained.delete(retained.keys().next().value!);
  }

  // The host answered a tab that asked for an instance: what was kept of the instance before the tab asked is let go.
  function forgetBefore(instanceId: string, mark: number) {
    const known = retained.get(instanceId);
    if (!known) return;
    const update = known.updateAt > mark ? known.update : null, last = known.lastAt > mark ? known.last : null;
    if (!update && !last) retained.delete(instanceId);
    else retained.set(instanceId, { update, updateAt: update ? known.updateAt : 0, last, lastAt: last ? known.lastAt : 0 });
  }

  // Gives an event to the tabs that listen to its instance, or keeps it for the one that comes late. Whether a tab heard it.
  function deliver(instanceId: string, event: CanvasInstanceEvent) {
    const listeners = attached.get(instanceId);
    if (listeners && listeners.size > 0) { for (const listener of [...listeners]) listener(event); return true; }
    retain(instanceId, event);
    return false;
  }

  // The requests and the closes each have their limit, so that one never takes the place of the other; their order stays.
  function keep(entry: (typeof waiting)[number]) {
    const closes = "closed" in entry;
    if (closes) {
      // An instance that was closed twice is one tab to take away, where its last close came.
      const again = waiting.findIndex(kept => "closed" in kept && kept.closed.instanceId === entry.closed.instanceId);
      if (again >= 0) waiting.splice(again, 1);
    }

    if (waiting.filter(kept => "closed" in kept === closes).length >= (closes ? retainedLimit : waitingOpenLimit)) waiting.splice(waiting.findIndex(kept => "closed" in kept === closes), 1);
    waiting.push(entry);
  }

  function open(request: CanvasOpenRequest) {
    if (onOpen) onOpen(request); else keep({ open: request });
  }

  // A close that no tab heard is the window's to follow: only it knows the tabs of the spaces it does not show.
  function closed(instance: CanvasClosedInstance) {
    if (onOpen) onClosed?.(instance); else keep({ closed: instance });
  }

  async function list() {
    const host = epoch;
    if (!host) return;
    const turn = ++listing;
    try {
      const reply = await api.list({ expectedEpoch: host }, { timeoutMilliseconds: 15_000 });
      if (turn !== listing || epoch !== host || reply.status !== "ok") return;
      catalog = reply.canvases;
      // An icon that is a file of the plugin comes with the list; a tab draws it from there.
      for (const item of catalog) pluginIconFiles.register(item.pluginKey, item.icon, item.iconData);
      version++;
      for (const listener of [...catalogListeners]) listener();
    } catch { /* The host is gone: the next connection lists again. */ }
  }

  function changed() { for (const listener of [...changeListeners]) listener(); }

  // What the host said of a connection of a script: frames are given in order, and the end of a connection after them.
  function deliverRpc(event: CanvasEvent) {
    if (!text(event.instanceId, 256) || !text(event.connection, 64)) return;
    const listener = rpcListeners.get(event.instanceId);
    if (!listener) return;
    if (event.kind === "rpc") { if (Array.isArray(event.frames)) listener.frames(event.connection, event.frames.filter((frame): frame is string => typeof frame === "string")); }
    else listener.closed(event.connection, typeof event.reason === "string" && event.reason.length <= 64 ? event.reason : "host_closed");
  }

  // A host that cannot be heard answers none of the calls it was given: every connection ends, and the scripts make theirs again.
  function endRpc(reason: string) { for (const listener of [...rpcListeners.values()]) listener.closed(null, reason); }

  const rpc: CanvasRpcCarrier = {
    // A host that is not known yet, or that does not answer, is `unreachable`: `unavailable` is the host's own word for an instance that has no calls.
    async open(instanceId) {
      const host = epoch;
      if (!host) return { status: "unreachable", connection: null, maximumFrameBytes: 0 };
      try { return await api.rpcOpen({ expectedEpoch: host, instanceId }, { timeoutMilliseconds: 15_000 }); }
      catch { return { status: "unreachable", connection: null, maximumFrameBytes: 0 }; }
    },
    async send(instanceId, connection, frames) {
      const host = epoch;
      if (!host) return "unreachable";
      try { return (await api.rpcSend({ expectedEpoch: host, instanceId, connection, frames: [...frames] }, { timeoutMilliseconds: 30_000 })).status; }
      catch { return "unreachable"; }
    },
    async close(instanceId, connection) {
      const host = epoch;
      if (!host) return;
      try { await api.rpcClose({ expectedEpoch: host, instanceId, connection }, { timeoutMilliseconds: 10_000 }); } catch { /* The host frees the session with its instance. */ }
    },
    listen(instanceId, listener) {
      rpcListeners.set(instanceId, listener);
      return () => { if (rpcListeners.get(instanceId) === listener) rpcListeners.delete(instanceId); };
    },
  };

  return {
    /** The canvases the plugins declare now. */
    getCatalog: () => catalog,
    /** Changes with each new listing: for `useSyncExternalStore`. */
    getVersion: () => version,
    /** Reads the canvases the plugins declare again: what the Canvases page asks for when it is shown. */
    refresh: () => list(),
    subscribeCatalog(listener: () => void) { catalogListeners.add(listener); return () => { catalogListeners.delete(listener); }; },
    /** Calls the listener when plugins started, were replaced or stopped, and when the host is reached again: a tab that waits for its plugin asks again. */
    subscribeChanges(listener: () => void) { changeListeners.add(listener); return () => { changeListeners.delete(listener); }; },
    /**
     * The window's way to take the requests of plugins for a tab, and to hear of the instances a plugin closed that no tab listened to:
     * the tab of such an instance is in a space the window does not show, or has not asked for its instance yet, and only the window can
     * take it away. What came before the window was ready is given to it now, in the order it came.
     */
    onOpenRequest(handler: ((request: CanvasOpenRequest) => void) | null, closedHandler: ((closed: CanvasClosedInstance) => void) | null = null) {
      onOpen = handler;
      onClosed = handler ? closedHandler : null;
      if (!handler) return;
      for (const entry of waiting.splice(0)) { if ("open" in entry) handler(entry.open); else closedHandler?.(entry.closed); }
    },
    /** The way the calls of the scripts of canvases reach their plugins. */
    rpc,
    /** Whether the page is connected to a host. */
    get connected() { return epoch !== null; },
    /**
     * Gives the events of an instance to a listener: first what came while no one listened (a state or a close, then an update newer
     * than `since`), then what comes. The returned function ends it.
     */
    attach(instanceId: string, since: number, listener: (event: CanvasInstanceEvent) => void) {
      const known = retained.get(instanceId);
      retained.delete(instanceId);
      let listeners = attached.get(instanceId);
      if (!listeners) attached.set(instanceId, listeners = new Set());
      listeners.add(listener);
      // A state that is kept came before the update that is kept: a later state or close would have made the update moot.
      if (known?.last) listener(known.last);
      if (known?.update && known.update.revision > since) listener(known.update);
      return () => {
        listeners.delete(listener);
        if (listeners.size === 0 && attached.get(instanceId) === listeners) attached.delete(instanceId);
      };
    },
    /** Opens the instance a tab shows. A host that cannot answer is `unavailable`. */
    async open(request: Readonly<{ pluginKey: string; canvasId: string; spaceId: string | null; projectId: string | null; sessionId: string | null; key: string | null; visible: boolean }>): Promise<CanvasOpenResponse> {
      const host = epoch;
      if (!host) return { status: "unavailable", instanceId: null, title: null, statusText: null, html: null, actions: false, revision: 0, package: null, icon: null, iconData: null, script: null, scriptProblem: null, input: null, layout: null };
      // A window that restores many tabs at once asks more at a time than the host serves: a call the host turned away for that is made again.
      for (let attempt = 1; ; attempt++) {
        try {
          const asked = arrivals;
          const reply = await api.open({ expectedEpoch: host, ...request }, { timeoutMilliseconds: 45_000 });
          pluginIconFiles.register(request.pluginKey, reply.icon, reply.iconData);
          if (reply.status === "ok" && reply.instanceId) forgetBefore(reply.instanceId, asked);
          return reply;
        } catch (error) {
          if (attempt >= openAttempts || (error as { code?: unknown } | null)?.code !== "too_many_requests") break;
          await new Promise<void>(resolve => timers.set(resolve, openRetryMilliseconds * attempt));
          if (epoch !== host) break;
        }
      }

      return { status: "unavailable", instanceId: null, title: null, statusText: null, html: null, actions: false, revision: 0, package: null, icon: null, iconData: null, script: null, scriptProblem: null, input: null, layout: null };
    },
    /**
     * Says whether a tab shows an instance. The answer is the one of the host: `ok`, or `unknown` when it has no such instance any more (it closes
     * the oldest hidden one to make room, and the tab asks for its instance again). `unreachable` when the host could not be told.
     */
    async setVisible(instanceId: string, visible: boolean): Promise<string> {
      const host = epoch;
      if (!host) return "unreachable";
      try { return (await inOrder(instanceId, () => api.visible({ expectedEpoch: host, instanceId, visible }, { timeoutMilliseconds: 10_000 }))).status; } catch { return "unreachable"; }
    },
    /** Closes the instance of a tab that was closed. */
    async close(instanceId: string): Promise<void> {
      const host = epoch;
      if (!host) return;
      try { await api.close({ expectedEpoch: host, instanceId }, { timeoutMilliseconds: 30_000 }); } catch { /* The plugin closes it with its own end. */ }
    },
    /** Closes the instances of a space that was deleted. */
    async closeSpace(spaceId: string): Promise<void> {
      const host = epoch;
      if (!host) return;
      try { await api.closeSpace({ expectedEpoch: host, spaceId }, { timeoutMilliseconds: 30_000 }); } catch { /* The instances wait to be asked for again, and are evicted in their turn. */ }
    },
    /** Raises the action of an element of a fragment. */
    async action(instanceId: string, action: string, value: string | null, values: Record<string, string>): Promise<CanvasActionResponse> {
      const host = epoch;
      if (!host) return { status: "unavailable", html: null, closed: false, revision: 0 };
      try { return await api.action({ expectedEpoch: host, instanceId, action, value, values }, { timeoutMilliseconds: 45_000 }); }
      catch { return { status: "unavailable", html: null, closed: false, revision: 0 }; }
    },
    /** Listens to one host until the returned function is called. */
    connect(hostEpoch: string) {
      const abort = new AbortController();
      let timer: unknown = null;
      epoch = hostEpoch;
      async function watch() {
        try {
          const events = await api.watch({ expectedEpoch: hostEpoch }, { signal: abort.signal });
          // A watch that was ended while it started is not the one of the page any more: the connections are those of the watch made after it.
          if (abort.signal.aborted) return;
          // Connected: read what plugins declare, and let the tabs that wait ask again.
          endRpc("watch_started");
          void list();
          changed();
          for await (const event of events) {
            if (abort.signal.aborted) return;
            if (event.kind === "open") {
              const request = readOpenRequest(event);
              if (!request) continue;
              // The plugin asks for the tab of an instance it closed before: the close that was kept for a tab that comes late is not said to
              // the tab it now asks for, which the window keeps or opens again.
              if (text(event.instanceId, 256) && retained.get(event.instanceId)?.last?.kind === "closed") retained.delete(event.instanceId);
              open(request);
            }
            else if (event.kind === "plugins") { void list(); changed(); }
            else if (event.kind === "rpc" || event.kind === "rpcClosed") deliverRpc(event);
            else {
              const read = readInstanceEvent(event);
              if (read && !deliver(read.instanceId, read.event) && read.event.kind === "closed") { const named = readClosedInstance(event); if (named) closed(named); }
            }
          }
        } catch { /* The channel ended: watch again below, unless the window is going away. */ }
        // A watch that was ended has said so already (below), and the connections of now are not its own.
        if (abort.signal.aborted) return;
        endRpc("watch_ended");
        timer = timers.set(() => void watch(), reconnectMilliseconds);
      }
      void watch();
      return () => {
        abort.abort();
        endRpc("watch_ended");
        if (timer !== null) timers.clear(timer);
        if (epoch === hostEpoch) epoch = null;
        retained.clear();
      };
    },
  };
}
