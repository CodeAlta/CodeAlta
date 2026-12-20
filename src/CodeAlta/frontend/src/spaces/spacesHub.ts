// The page's link to the spaces of the catalog: what they are now, what their sessions do, and the calls that change them.
import type { spaces as spacesService, SpaceChangeResponse, SpaceSessionActivity, SpaceSessionResourcesResponse } from "#neoastra";
import { createOrderedCalls } from "../orderedCalls";
import { createOpenSessionsPublisher } from "../sessionLeases/sessionLeases";
import { defaultSpace, noAssignments, readAssignments, readSessionActivity, readSpaces, sameSessions, sameSpaces, spaceActivities, type ResourceAssignments,
  type Space, type SpaceActivity, type SpaceResourceKind } from "./spaces";

export type SpacesApi = Pick<typeof spacesService, "list" | "create" | "update" | "delete" | "assign" | "reorder" | "shown" | "activity" | "watch"
  | "assignments" | "assignResource" | "setAgentPrompt" | "sessionResources" | "setDisabledTools"> & Partial<Pick<typeof spacesService, "openSessions">>;
/** A request that reaches the page from elsewhere: show a space, read the spaces again, or read the sessions again. */
export type SpacesRequestKind = "show" | "changed" | "sessions";
type Timers = Readonly<{ set: (run: () => void, milliseconds: number) => unknown; clear: (timer: unknown) => void }>;

/** What the page shows of the spaces. `loaded` is false until the host answered once. */
export type SpacesState = Readonly<{
  loaded: boolean;
  /** Whether the host keeps spaces: a window without a host of its own has the default space alone. */
  available: boolean;
  spaces: readonly Space[];
  /** The sessions that run, work in the background, failed or wait for the user, in any space. */
  sessions: readonly SpaceSessionActivity[];
  /** What the sessions of each space are doing, by the identifier of the space. */
  activity: ReadonlyMap<string, SpaceActivity>;
  /** The spaces of the providers, MCP servers, plugins, skills and agent prompts that list some. */
  assignments: ResourceAssignments;
}>;

/** How a change ended: done, or refused with what the host said. */
export type SpaceOutcome = Readonly<{ ok: boolean; status: string; message: string | null; space: Space | null;
  /** What came of the sessions a change of the spaces of a project moved; absent for a change that moves none. */
  sessions?: SessionsOutcome }>;

/**
 * The sessions of a project that go from one space to another once the project changed spaces: what a drag of the
 * project between spaces asks.
 */
export type SessionsMove = Readonly<{ from: string; to: string }>;

/**
 * What came of the sessions of a project that were to move: how many did, the ones at work that stayed, and the
 * status of the move (`ok`, or why none could move).
 */
export type SessionsOutcome = Readonly<{ moved: number; left: readonly Readonly<{ sessionId: string; title: string }>[]; status: string }>;

const noActivity: ReadonlyMap<string, SpaceActivity> = new Map();
const noSessions: readonly SpaceSessionActivity[] = Object.freeze([]);
const empty: SpacesState = { loaded: false, available: false, spaces: [defaultSpace], sessions: noSessions, activity: noActivity, assignments: noAssignments };
// Whether two readings assign the same resources to the same spaces.
function sameAssignments(left: ResourceAssignments, right: ResourceAssignments): boolean {
  return left === right || (Object.keys(left) as SpaceResourceKind[]).every(kind => left[kind].size === right[kind].size
    && [...left[kind]].every(([key, spaces]) => { const other = right[kind].get(key); return !!other && other.length === spaces.length && other.every((id, at) => id === spaces[at]); }));
}
/** How long the page waits before it listens again after the host stopped telling. */
export const reconnectMilliseconds = 2000;
/** How often the page asks what the sessions do: which ones run, failed or wait for the user. */
export const activityMilliseconds = 4000;

export type SpacesHub = ReturnType<typeof createSpacesHub>;

/**
 * Keeps what the host says of the spaces. It lists once it is connected, again each time the host says they
 * changed, and when a call that changes something returns. It also asks, every few seconds, what the sessions
 * are doing: the window marks the ones that wait for the user, and says what each space is doing once there is
 * more than the default one.
 */
export function createSpacesHub(api: SpacesApi, timers: Timers = { set: (run, milliseconds) => setTimeout(run, milliseconds), clear: timer => clearTimeout(timer as number) },
  visible: () => boolean = () => typeof document === "undefined" || document.visibilityState !== "hidden") {
  let state = empty;
  let epoch: string | null = null;
  // The host keeps the space it was told last: a switch through several spaces tells it in the order they were shown.
  const inOrder = createOrderedCalls();
  let listing = 0;
  let latest: Promise<void> = Promise.resolve();
  let request: (kind: SpacesRequestKind, spaceId: string | null) => void = () => { };
  // The session tabs of the page, told to the host one set at a time, and told again to a host the page connects to.
  let openTabs: readonly string[] | null = null;
  const openSessions = createOpenSessionsPublisher(async (host, sessionIds) => {
    if (!api.openSessions || epoch !== host) return false;
    return (await api.openSessions({ expectedEpoch: host, sessionIds: [...sessionIds] }, { timeoutMilliseconds: 10_000 })).status === "ok";
  });
  const listeners = new Set<() => void>();
  const waiters = new Set<() => void>();
  const notify = () => { for (const listener of [...listeners]) listener(); };
  const settle = () => { for (const waiter of [...waiters]) waiter(); waiters.clear(); };

  function show(next: SpacesState) {
    state = next;
    notify();
    if (next.loaded) settle();
  }

  async function list() {
    const host = epoch;
    if (!host) return;
    const turn = ++listing;
    const own = (async () => {
      try {
        const [reply, assigned] = await Promise.all([api.list({ expectedEpoch: host }, { timeoutMilliseconds: 15_000 }),
          api.assignments({ expectedEpoch: host }, { timeoutMilliseconds: 15_000 }).catch(() => null)]);
        // A later listing already answered, or is about to: this one says nothing newer.
        if (turn !== listing || epoch !== host) return;
        // A host without spaces, or a catalog that cannot be read now: the window goes on with the default space, and forgets nothing.
        if (reply.status !== "ok") { show({ ...empty, loaded: true }); return; }
        const spaces = readSpaces(reply.spaces);
        const kept = sameSpaces(state.spaces, spaces) ? state.spaces : spaces;
        // A reading of the assignments that failed keeps the last one.
        const read = assigned ? readAssignments(assigned) : state.assignments;
        const assignments = sameAssignments(state.assignments, read) ? state.assignments : read;
        if (state.loaded && state.available && kept === state.spaces && assignments === state.assignments) return;
        // The spaces changed: what their sessions do is worked out again from the last reading.
        show({ loaded: true, available: true, spaces: kept, sessions: state.sessions,
          activity: kept.length > 1 ? spaceActivities(kept, state.sessions) : noActivity, assignments });
      } catch {
        // The host is gone: the next connection lists again. Who waited for a first answer goes on with the default space.
        if (turn === listing && epoch === host && !state.loaded) show({ ...empty, loaded: true });
      }
    })();
    latest = own;
    for (let waited = own; ; waited = latest) {
      await waited;
      if (waited === latest) return;
    }
  }

  // One reading of the activity at a time: a host that answers slowly gets no pile of readings, only one more once
  // the one in flight is answered when it was asked for meanwhile.
  let activityReading: Promise<void> | null = null;
  let activityAgain = false;
  function readActivity(): Promise<void> {
    if (activityReading) { activityAgain = true; return activityReading; }
    activityReading = (async () => {
      try {
        do { activityAgain = false; await readActivityOnce(); } while (activityAgain);
      } finally { activityReading = null; }
    })();
    return activityReading;
  }

  async function readActivityOnce() {
    const host = epoch;
    if (!host || !state.available) return;
    try {
      const reply = await api.activity({ expectedEpoch: host }, { timeoutMilliseconds: 10_000 });
      if (epoch !== host || reply.status !== "ok") return;
      const sessions = reply.sessions.map(readSessionActivity).filter(session => session !== null);
      // The sessions are known with one space too: the window marks the ones that wait for the user. What each
      // space is doing is only worked out when there is more than the default one.
      if (!sameSessions(state.sessions, sessions))
        show({ ...state, sessions, activity: state.spaces.length > 1 ? spaceActivities(state.spaces, sessions) : noActivity });
    } catch { /* What was known stays until the next reading. */ }
  }

  async function change(call: (host: string) => Promise<SpaceChangeResponse>): Promise<SpaceOutcome> {
    const host = epoch;
    if (!host) return { ok: false, status: "unavailable", message: null, space: null };
    try {
      const reply = await call(host);
      await list();
      const space = reply.space ? readSpaces([reply.space]).find(item => item.id === reply.space!.id) ?? null : null;
      const sessions = typeof reply.sessionsStatus === "string" ? {
        moved: typeof reply.movedSessions === "number" ? reply.movedSessions : 0, status: reply.sessionsStatus,
        left: (reply.leftSessions ?? []).filter(left => typeof left?.sessionId === "string")
          .map(left => ({ sessionId: left.sessionId, title: typeof left.title === "string" ? left.title : "" })),
      } : undefined;
      return { ok: reply.status === "ok", status: reply.status, message: reply.message ?? null, space, ...(sessions ? { sessions } : {}) };
    } catch { return { ok: false, status: "failed", message: null, space: null }; }
  }

  return {
    subscribe(listener: () => void) { listeners.add(listener); return () => { listeners.delete(listener); }; },
    getSnapshot: () => state,
    /**
     * Waits for the first answer of the host about the spaces, at most the time given: what a window that
     * restores a space needs before it shows the projects of that space alone.
     */
    whenLoaded(milliseconds: number): Promise<void> {
      if (state.loaded) return Promise.resolve();
      return new Promise(resolve => {
        const done = () => { timers.clear(timer); waiters.delete(done); resolve(); };
        const timer = timers.set(done, milliseconds);
        waiters.add(done);
      });
    },
    /** What the page does with a request that reaches it from elsewhere: show a space, or take a change into account. */
    onRequest(handler: (kind: SpacesRequestKind, spaceId: string | null) => void) { request = handler; },
    /**
     * Tells the host the sessions the page has a tab of (the main page: in every space): it holds them while they are
     * open, so that another process does not run them. A set already told is not told again.
     */
    openSessions(sessionIds: readonly string[]) {
      openTabs = sessionIds;
      const host = epoch;
      if (host && state.available) void openSessions.publish(host, sessionIds);
    },
    /** Listens to one host until the returned function is called. */
    connect(hostEpoch: string) {
      const abort = new AbortController();
      let timer: unknown = null;
      let clock: unknown = null;
      epoch = hostEpoch;
      const tick = () => { clock = timers.set(() => { if (visible()) void readActivity(); tick(); }, activityMilliseconds); };
      let watched = false;
      async function watch() {
        try {
          const events = await api.watch({ expectedEpoch: hostEpoch }, { signal: abort.signal });
          // The end of the last watch made the host forget the tabs of the page: they are told again.
          if (watched && openTabs) { openSessions.forget(); void openSessions.publish(hostEpoch, openTabs); }
          watched = true;
          for await (const event of events) {
            if (abort.signal.aborted) return;
            if (event.kind === "show" && typeof event.spaceId === "string") { await list(); request("show", event.spaceId); }
            else if (event.kind === "changed") { await list(); request("changed", null); }
            // A session another process writes was listed, changed or released: what the sessions do is read again too.
            else if (event.kind === "sessions") { void readActivity(); request("sessions", null); }
            // A session got or lost its unread mark: what the sessions do is read again, and only that.
            else if (event.kind === "activity") void readActivity();
          }
        } catch { /* Told again below. */ }
        if (!abort.signal.aborted) timer = timers.set(() => void watch(), reconnectMilliseconds);
      }
      // A host that keeps no spaces has nothing to tell: the window then has the default space alone.
      void list().then(() => {
        if (abort.signal.aborted || !state.available) return;
        void watch();
        void readActivity();
        if (openTabs) void openSessions.publish(hostEpoch, openTabs);
        tick();
      });
      return () => {
        abort.abort();
        if (timer !== null) timers.clear(timer);
        if (clock !== null) timers.clear(clock);
        if (epoch === hostEpoch) { epoch = null; state = { ...empty, loaded: state.loaded }; notify(); }
      };
    },
    /** A window without a host of its own: it has the default space alone, and nobody waits for more. */
    unavailable() { if (!epoch && !state.loaded) show({ ...empty, loaded: true }); },
    /** Reads the spaces again. */
    refresh: () => list(),
    /** Reads again what the sessions of the spaces do. */
    refreshActivity: () => readActivity(),
    /** Tells the host which space the page shows: the commands of the sessions read it as their current space. */
    shown(id: string) {
      const host = epoch;
      if (host) void inOrder("shown", () => api.shown({ expectedEpoch: host, id }, { timeoutMilliseconds: 10_000 })).catch(() => { /* The host then goes on with what it knew. */ });
    },
    /** Creates a space; with `copyFrom`, it starts with the setup of that space (not its identity nor its projects). */
    create: (name: string, description: string | null, icon: string | null, color: string | null, projectIds: readonly string[] = [], copyFrom: string | null = null) =>
      change(host => api.create({ expectedEpoch: host, name, description, icon, color, projectIds, copyFrom }, { timeoutMilliseconds: 30_000 })),
    /** Changes a space: a value left null stays as it is, an empty one is removed. */
    update: (id: string, edit: Readonly<{ name?: string | null; description?: string | null; icon?: string | null; color?: string | null }>) =>
      change(host => api.update({ expectedEpoch: host, id, name: edit.name ?? null, description: edit.description ?? null, icon: edit.icon ?? null, color: edit.color ?? null },
        { timeoutMilliseconds: 30_000 })),
    /** Deletes a space. Its own scenes move to the global folder, unless `deleteScenes` asks to remove them with it. */
    remove: (id: string, deleteScenes = false) => change(host => api.delete({ expectedEpoch: host, id, deleteScenes }, { timeoutMilliseconds: 30_000 })),
    /**
     * Makes a project join spaces and leave others, in one edit; with `sessions`, its sessions in one space then go to
     * another one. Moving them can take a while: the call waits longer then.
     */
    assign: (projectId: string, join: readonly string[], leave: readonly string[] = [], sessions: SessionsMove | null = null) =>
      change(host => api.assign({ expectedEpoch: host, projectId, join, leave, sessionsFrom: sessions?.from ?? null, sessionsTo: sessions?.to ?? null },
        { timeoutMilliseconds: sessions ? 120_000 : 30_000 })),
    reorder: (ids: readonly string[]) => change(host => api.reorder({ expectedEpoch: host, ids }, { timeoutMilliseconds: 30_000 })),
    /** Assigns a resource to spaces; an empty list puts it in every space. */
    assignResource: (kind: SpaceResourceKind, key: string, spaces: readonly string[]) =>
      change(host => api.assignResource({ expectedEpoch: host, kind, key, spaces }, { timeoutMilliseconds: 30_000 })),
    /** Sets the agent prompt the new sessions of a space start with; null for the default one. */
    setAgentPrompt: (id: string, agentPrompt: string | null) =>
      change(host => api.setAgentPrompt({ expectedEpoch: host, id, agentPrompt }, { timeoutMilliseconds: 30_000 })),
    /** Sets the built-in tools the sessions of a space do without; an empty list for none. */
    setDisabledTools: (id: string, tools: readonly string[]) =>
      change(host => api.setDisabledTools({ expectedEpoch: host, id, tools }, { timeoutMilliseconds: 30_000 })),
    /** Reads what a session can use: its space and the resources of that space that are turned on. Null when the host cannot say. */
    async sessionResources(sessionId: string): Promise<SpaceSessionResourcesResponse | null> {
      const host = epoch;
      if (!host || !state.available) return null;
      try {
        const reply = await api.sessionResources({ expectedEpoch: host, sessionId }, { timeoutMilliseconds: 15_000 });
        return reply.status === "ok" ? reply : null;
      } catch { return null; }
    },
    /** The host the hub listens to; null while it listens to none. */
    hostEpoch: () => epoch,
  };
}
