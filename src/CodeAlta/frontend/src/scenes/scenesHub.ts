// The page's link to the scenes of the host: the layers of each context a pane shows (its space, project and session),
// the catalog of each context, the picker's preview, and the calls that change a selection. Lazy by design: a window
// whose host has no scene configured anywhere only listens (`scenes.watch`), and reads nothing until a selection is
// made, or the user opens what shows the scenes (Settings › Appearance, the picker, the appearance of a space or of a
// project). The catalog (with its thumbnails) is read only while something shows it.
import type { SceneApproveRequest, SceneDuplicateRequest, SceneDuplicateResponse, SceneEffectiveReportRequest, SceneIdRequest, SceneProblemDto, SceneSelectionRequest,
  SceneShaderSourceResponse, SceneStatusResponse, scenes as scenesService } from "#neoastra";
import type { SceneBaseline } from "./sceneResolution";
import { emptySceneLayers, isSceneMotion, isSceneRef, sceneReferenceMap, readGlobalScenePreferences, readScene, readSceneLayers, readScopedAppearance, sceneNone, sceneWarmCacheKey,
  sceneWithoutAssets, type EffectiveAppearance, type GlobalScenePreferences, type Scene, type SceneLayers } from "./sceneTypes";

export type ScenesApi = Pick<typeof scenesService, "list" | "resolve" | "setSelection" | "setDisabled" | "approve" | "shaderSource" | "duplicate" | "delete" | "reveal" | "capturePreview" | "reportEffective" | "watch">;

/** Where a pane is: its space, its project and its session; null for a chat, a draft, or no session. */
export type SceneContext = Readonly<{ spaceId: string | null; projectId: string | null; sessionId: string | null }>;
export const sceneContextKey = (context: SceneContext) => `${context.spaceId ?? ""}\u0000${context.projectId ?? ""}\u0000${context.sessionId ?? ""}`;
const catalogKey = (spaceId: string | null, projectId: string | null) => `${spaceId ?? ""}\u0000${projectId ?? ""}`;

export type SceneProblem = Readonly<{ scope: string; sceneId: string; path: string; message: string }>;

/** The catalog of a context: every scene it can show, by reference. */
export type SceneCatalog = Readonly<{ loaded: boolean; status: string; scenes: readonly Scene[]; byRef: ReadonlyMap<string, Scene>; problems: readonly SceneProblem[]; globalDirectory: string | null }>;
const emptyCatalog: SceneCatalog = Object.freeze({ loaded: false, status: "", scenes: [], byRef: new Map(), problems: [], globalDirectory: null });

/** The layers of a context, and whether the host has answered for them. */
export type SceneContextState = Readonly<{ loaded: boolean; status: string; layers: SceneLayers }>;

/** Where a selection is written. */
export type SceneSelectionTarget = "global" | "space" | "project-user" | "project-repo" | "session";
/** A change of a selection: its target, and only the values that change. */
export type SceneSelectionChange = Readonly<{ target: SceneSelectionTarget }> & Partial<Omit<SceneSelectionRequest, "expectedEpoch" | "expectedRevision" | "target">>;

export type ScenesHubState = Readonly<{
  /** The host the hub listens to; null in a window without one, where no scene is shown. */
  epoch: string | null;
  /** No scene is shown, whatever is configured: the window started with `--no-scenes`, or the user disabled every scene. */
  scenesDisabled: boolean;
  /** Disabled by `--no-scenes`: nothing turns the scenes on again before the next start. Known once the host answered. */
  scenesDisabledByFlag: boolean;
  /** Whether the hub reads the host. A window whose host has no scene configured only listens until something wakes it. */
  active: boolean;
  /** Grows with every change: the panes read their layers and catalogs again. */
  revision: number;
}>;

/** What the boot status says of the scenes when the window connects to its host. */
export type ScenesBootHint = Readonly<{
  /** The window started with `--no-scenes`, or the user disabled every scene. */
  scenesDisabled?: boolean;
  /** A scene, a scoped appearance or an approval exists somewhere: the panes read their layers at once. */
  scenesConfigured?: boolean;
}>;

/** What the picker shows in the window while open; nothing of it is saved. */
export type ScenePreviewStore = Readonly<{ get: () => EffectiveAppearance | null; set: (preview: EffectiveAppearance | null) => void; subscribe: (listener: () => void) => () => void }>;

/** What the window kept of its last global scene: shown before the host answers, so that the start does not flash. */
export type SceneWarmCache = Readonly<{ global: GlobalScenePreferences; scene: Scene | null }>;

type Timers = Readonly<{ set: (run: () => void, milliseconds: number) => unknown; clear: (timer: unknown) => void }>;
const defaultTimers: Timers = { set: (run, milliseconds) => setTimeout(run, milliseconds), clear: timer => clearTimeout(timer as number) };

/** How long the hub waits before it listens again after the host stopped telling. */
export const sceneReconnectMilliseconds = 2000;
/** How long the hub gathers the invalidations of a burst before it reads again. */
export const sceneCoalesceMilliseconds = 40;
/** How long the window waits before it tells the host what it shows. */
export const sceneReportMilliseconds = 300;

export type ScenesHub = ReturnType<typeof createScenesHub>;

/**
 * Reads the warm cache of the window; null for none, or one that cannot be read. Whatever was stored, the scene is
 * read without the addresses of its files, without its shader and without its approval: those are of another run.
 */
export function readSceneWarmCache(read: () => string | null): SceneWarmCache | null {
  try {
    const value = JSON.parse(read() ?? "null") as { global?: unknown; scene?: unknown } | null;
    if (!value || typeof value !== "object") return null;
    const global = readGlobalScenePreferences(value.global as Parameters<typeof readGlobalScenePreferences>[0]);
    const scene = value.scene && typeof value.scene === "object" ? sceneWithoutAssets(readScene(value.scene as Parameters<typeof readScene>[0])) : null;
    return { global, scene: scene && isSceneRef(scene.ref) && scene.ref === global.scene ? scene : null };
  } catch { return null; }
}

// One value read from the host, one read at a time. A change told while it is read is read again after that read; the
// reply of a read that a reconnect superseded is dropped; a value nothing shows is read again when it is shown.
type Reader = { reading: Promise<void> | null; generation: number; dirty: boolean; dirtyDuringRead: boolean };
const newReader = (): Reader => ({ reading: null, generation: 0, dirty: false, dirtyDuringRead: false });
const done = Promise.resolve();

type ContextEntry = { context: SceneContext; watchers: number; /** The layers as the host last answered. */ confirmed: SceneLayers; state: SceneContextState; reader: Reader };
type CatalogEntry = { spaceId: string | null; projectId: string | null; subscribers: number; catalog: SceneCatalog; reader: Reader };
// The writes of one scope (the global preferences, a space, a project, a session), one at a time: the one the host has,
// and what was asked meanwhile, merged into the next one. `base` is the revision the next write goes with: the one of
// the layers the user changed, or undefined for the one the host gives after the write before it.
type WriteQueue = { key: string; context: SceneContext; sent: SceneSelectionChange | null; waiting: SceneSelectionChange | null; base: string | null | undefined;
  settle: ((reply: SceneStatusResponse) => void)[]; running: boolean };

const mergeChanges = (first: SceneSelectionChange, next: SceneSelectionChange): SceneSelectionChange => {
  const merged: Record<string, unknown> = { ...first };
  for (const [name, value] of Object.entries(next)) if (value !== undefined) merged[name] = value;
  return merged as SceneSelectionChange;
};

/**
 * Creates the hub. `api` may be absent (a window whose bundle has no scenes service): the hub then says every context
 * shows no scene, and asks nothing. `writesWarmCache` is for the main window: the others read what it kept.
 */
export function createScenesHub(api: ScenesApi | undefined, options: Readonly<{ timers?: Timers; storage?: Pick<Storage, "getItem" | "setItem" | "removeItem"> | null; writesWarmCache?: boolean }> = {}) {
  const timers = options.timers ?? defaultTimers;
  const storage = options.storage === undefined ? (typeof localStorage === "undefined" ? null : localStorage) : options.storage;
  const writesWarmCache = options.writesWarmCache === true;
  const available = !!api && typeof api.resolve === "function";
  let state: ScenesHubState = { epoch: null, scenesDisabled: false, scenesDisabledByFlag: false, active: false, revision: 0 };
  const listeners = new Set<() => void>();
  const notify = () => { state = { ...state, revision: state.revision + 1 }; for (const listener of [...listeners]) listener(); };
  const contexts = new Map<string, ContextEntry>();
  const catalogs = new Map<string, CatalogEntry>();
  const writes = new Map<string, WriteQueue>();
  let warm: SceneWarmCache | null = null;
  // The global preferences as the host last answered: what the warm cache keeps.
  let confirmedGlobal: GlobalScenePreferences | null = null;
  // The user opened something that shows the scenes: the hub stays awake across the hosts of this window.
  let wanted = false;
  let abort: AbortController | null = null;
  let coalesce: unknown = null;

  // The picker's preview: a store of its own, so that only what shows it listens while a slider moves.
  let preview: EffectiveAppearance | null = null;
  const previewListeners = new Set<() => void>();
  const previewStore: ScenePreviewStore = {
    get: () => preview,
    set: next => { if (next === preview) return; preview = next; for (const listener of [...previewListeners]) listener(); notify(); },
    subscribe: listener => { previewListeners.add(listener); return () => { previewListeners.delete(listener); }; },
  };

  // Whether the host is read: never before something woke the hub, and never once the host said `--no-scenes`.
  const reads = () => available && state.epoch !== null && state.active && !state.scenesDisabledByFlag;

  function read(reader: Reader, shown: () => boolean, ask: (host: string, current: () => boolean) => Promise<void>): Promise<void> {
    const host = state.epoch;
    if (!host || !reads()) { reader.dirty = true; return done; }
    if (reader.reading) return reader.reading;
    reader.dirty = false; reader.dirtyDuringRead = false;
    const generation = ++reader.generation;
    const current = () => state.epoch === host && reader.generation === generation && !reader.dirtyDuringRead;
    const run: Promise<void> = (async () => {
      // The reader holds this read before anything of it ends.
      await null;
      try { if (current()) await ask(host, current); }
      finally {
        if (reader.generation === generation) {
          reader.reading = null;
          // Told of a change while it was read: what was read may be the state before the change.
          if (reader.dirtyDuringRead) { reader.dirtyDuringRead = false; if (shown()) await read(reader, shown, ask); else reader.dirty = true; }
        }
      }
    })();
    reader.reading = run;
    return run;
  }
  // The value changed on the host: read again now when it is shown, after the read in flight when there is one, and
  // when it is shown again otherwise.
  function refresh(reader: Reader, shown: () => boolean, ask: (host: string, current: () => boolean) => Promise<void>): Promise<void> {
    if (reader.reading) { reader.dirtyDuringRead = true; return reader.reading; }
    if (!shown() || !reads()) { reader.dirty = true; return done; }
    return read(reader, shown, ask);
  }
  // The read in flight, if any, is of before a reconnect: its reply is dropped, and the value is read again.
  function supersede(reader: Reader) { reader.generation++; reader.reading = null; reader.dirtyDuringRead = false; reader.dirty = true; }

  const initialLayers = (): SceneLayers => warm ? { ...emptySceneLayers, global: warm.global } : emptySceneLayers;
  function entryOf(context: SceneContext): ContextEntry {
    const key = sceneContextKey(context);
    let entry = contexts.get(key);
    if (!entry) { const layers = initialLayers(); entry = { context, watchers: 0, confirmed: layers, state: { loaded: false, status: "", layers }, reader: newReader() }; contexts.set(key, entry); }
    return entry;
  }

  // What the host says of the kill switch, in a reply it answered.
  function noteDisabled(reply: Readonly<{ status: string; scenesDisabled: boolean; scenesDisabledByFlag?: boolean | null }>) {
    if (reply.status !== "ok") return;
    const disabled = reply.scenesDisabled === true, byFlag = reply.scenesDisabledByFlag === true;
    if (disabled !== state.scenesDisabled || byFlag !== state.scenesDisabledByFlag) state = { ...state, scenesDisabled: disabled, scenesDisabledByFlag: byFlag };
  }

  const layersShown = (entry: ContextEntry) => () => entry.watchers > 0;
  const askLayers = (entry: ContextEntry) => async (host: string, current: () => boolean) => {
    try {
      const reply = await api!.resolve({ expectedEpoch: host, spaceId: entry.context.spaceId, projectId: entry.context.projectId, sessionId: entry.context.sessionId }, { timeoutMilliseconds: 15_000 });
      // The window connects to another host, or listens again: the answer is of before, and the read is made again.
      if (!current() || reply.status === "stale_epoch") return;
      noteDisabled(reply);
      if (reply.status === "ok") {
        entry.confirmed = readSceneLayers(reply);
        confirmedGlobal = entry.confirmed.global;
        entry.state = { loaded: true, status: "ok", layers: withWrites(entry) };
        rememberWarmScene();
      } else entry.state = { ...entry.state, loaded: true, status: reply.status };
    } catch { if (current()) entry.state = { ...entry.state, loaded: true, status: "failed" }; }
    if (current()) notify();
  };
  const readLayers = (entry: ContextEntry) => read(entry.reader, layersShown(entry), askLayers(entry));
  const refreshLayers = (entry: ContextEntry) => refresh(entry.reader, layersShown(entry), askLayers(entry));

  function catalogEntry(spaceId: string | null, projectId: string | null): CatalogEntry {
    const key = catalogKey(spaceId, projectId);
    let entry = catalogs.get(key);
    if (!entry) { entry = { spaceId, projectId, subscribers: 0, catalog: emptyCatalog, reader: newReader() }; catalogs.set(key, entry); }
    return entry;
  }
  const catalogShown = (entry: CatalogEntry) => () => entry.subscribers > 0;
  const askCatalog = (entry: CatalogEntry) => async (host: string, current: () => boolean) => {
    try {
      const reply = await api!.list({ expectedEpoch: host, spaceId: entry.spaceId, projectId: entry.projectId }, { timeoutMilliseconds: 20_000 });
      if (!current() || reply.status === "stale_epoch") return;
      if (reply.status === "ok") {
        const scenes = reply.scenes.map(readScene);
        entry.catalog = { loaded: true, status: "ok", scenes, byRef: sceneReferenceMap(scenes, entry.projectId),
          problems: reply.problems.map((problem: SceneProblemDto) => ({ scope: problem.scope, sceneId: problem.sceneId, path: problem.path, message: problem.message })), globalDirectory: reply.globalDirectory ?? null };
        rememberWarmScene();
      } else entry.catalog = { ...entry.catalog, loaded: true, status: reply.status };
    } catch { if (current()) entry.catalog = { ...entry.catalog, loaded: true, status: "failed" }; }
    if (current()) notify();
  };
  const readCatalog = (entry: CatalogEntry) => read(entry.reader, catalogShown(entry), askCatalog(entry));

  // The invalidations of a burst (a resync, several files written) are read once.
  function invalidate(what: { layers?: boolean; catalogs?: boolean }) {
    const mark = (reader: Reader) => { if (reader.reading) reader.dirtyDuringRead = true; else reader.dirty = true; };
    if (what.layers) for (const entry of contexts.values()) mark(entry.reader);
    if (what.catalogs) for (const entry of catalogs.values()) mark(entry.reader);
    if (coalesce !== null) return;
    coalesce = timers.set(() => {
      coalesce = null;
      for (const entry of catalogs.values()) if (entry.reader.dirty && entry.subscribers) void readCatalog(entry);
      for (const entry of contexts.values()) if (entry.reader.dirty && entry.watchers) void readLayers(entry);
    }, sceneCoalesceMilliseconds);
  }

  // The hub starts to read the host: what the panes show is read now, and read again when the host says it changed.
  // True when it started now: everything shown is then being read as it is on the host.
  function wake(): boolean {
    if (state.active || !available || state.epoch === null) return false;
    state = { ...state, active: true };
    for (const entry of contexts.values()) if (entry.watchers > 0 && (!entry.state.loaded || entry.reader.dirty)) void readLayers(entry);
    for (const entry of catalogs.values()) if (entry.subscribers > 0 && (!entry.catalog.loaded || entry.reader.dirty)) void readCatalog(entry);
    notify();
    return true;
  }

  // The host listens again after it stopped telling: what changed meanwhile was not told. Everything shown is read
  // again, the replies of the reads of before are dropped, and the host is told again what the window shows (it forgot
  // it when the channel ended).
  function resynchronize() {
    for (const entry of contexts.values()) { supersede(entry.reader); if (entry.watchers > 0) void readLayers(entry); }
    for (const entry of catalogs.values()) { supersede(entry.reader); if (entry.subscribers > 0) void readCatalog(entry); }
    lastReport = "";
    if (lastRequest) report(lastRequest);
  }

  async function watch(host: string, signal: AbortSignal) {
    let dropped = false;
    while (!signal.aborted && state.epoch === host) {
      try {
        const events = await api!.watch({ expectedEpoch: host }, { signal });
        for await (const event of events) {
          if (signal.aborted) return;
          switch (event.kind) {
            case "ready":
              if (dropped) { dropped = false; if (!wake()) resynchronize(); }
              else if (event.sceneRef === "configured") { wake(); }
              break;
            // A scene was written or removed: it changes nothing for a window that shows none.
            case "catalog": invalidate({ catalogs: true, layers: true }); break;
            case "trust": case "resync": if (!wake()) invalidate({ catalogs: true, layers: true }); break;
            // A selection (including the kill switch) or the preview of a session: a window that only listened starts to read.
            case "selection": if (!wake()) invalidate({ layers: true, catalogs: true }); break;
            default: if (!wake()) invalidate({ layers: true }); break;
          }
        }
      } catch { /* Listened to again below. */ }
      if (signal.aborted || state.epoch !== host) return;
      dropped = true;
      await new Promise<void>(resolve => {
        const finish = () => { signal.removeEventListener("abort", finish); timers.clear(timer); resolve(); };
        const timer = timers.set(finish, sceneReconnectMilliseconds);
        signal.addEventListener("abort", finish, { once: true });
      });
    }
  }

  // What the active pane shows, told to the host once it settles: `alta scene current` reads it.
  let reportTimer: unknown = null;
  let lastReport = "";
  let lastRequest: Omit<SceneEffectiveReportRequest, "expectedEpoch"> | null = null;
  function report(request: Omit<SceneEffectiveReportRequest, "expectedEpoch">) {
    const host = state.epoch;
    if (!host || !reads()) return;
    const text = JSON.stringify(request);
    if (text === lastReport) return;
    lastReport = text;
    lastRequest = request;
    if (reportTimer !== null) timers.clear(reportTimer);
    reportTimer = timers.set(() => {
      reportTimer = null;
      if (state.epoch !== host) return;
      void api!.reportEffective({ expectedEpoch: host, ...request }, { timeoutMilliseconds: 8_000 }).catch(() => { /* The host computes it itself then. */ });
    }, sceneReportMilliseconds);
  }
  /**
   * Tells the host what the pane in front shows; `visible` is false while no session pane is on screen (a file tab, or
   * Settings, is in front), and the host then forgets what this window showed. A window that only listens tells nothing.
   */
  function reportEffective(context: SceneContext, effective: EffectiveAppearance, baseline: SceneBaseline, systemDark: boolean, visible = true) {
    if (!reads()) return;
    const source = effective.unresolvedRef?.source ?? effective.sceneSource;
    report({
      sessionId: context.sessionId, spaceId: context.spaceId, projectId: context.projectId,
      sceneRef: effective.sceneRef ?? sceneNone, sceneName: effective.scene?.name ?? null, sceneSource: source === "none" || source === "scene" || source === "baseline" ? "global" : source,
      unresolvedSceneRef: effective.unresolvedRef?.ref ?? null, unresolvedReason: effective.unresolvedRef?.reason ?? null, visible,
      matchSceneTheme: effective.matchSceneTheme, theme: effective.theme, darker: effective.darker, colorScheme: effective.colorScheme, motion: effective.motion,
      customOpacity: effective.customOpacity, timelineOpacity: effective.timelineOpacity, promptOpacity: effective.promptOpacity,
      baselineTheme: baseline.theme === "system" ? (systemDark ? "dark" : "light") : baseline.theme, baselineDarker: baseline.darker, baselineColorScheme: baseline.colorScheme,
    });
  }

  // The globally valid scene a reference names in any catalog the window has read; undefined while it has read none.
  // Never returns space- or project-scoped scenes so scoped metadata cannot leak into the global warm cache.
  function sceneOfAnyCatalog(ref: string): Scene | null | undefined {
    let read = false;
    for (const entry of catalogs.values()) {
      if (!entry.catalog.loaded || entry.catalog.status !== "ok") continue;
      read = true;
      const scene = entry.catalog.byRef.get(ref.toLowerCase());
      if (scene && scene.scope !== "project" && scene.scope !== "space") return scene;
    }
    return read ? null : undefined;
  }

  // The main window keeps the global scene the host confirmed for the next start: its preferences and what a scene
  // says of itself, never a preview, a scene of a space or of a project, an address of a file or an approval.
  let warmText: string | null | undefined;
  function rememberWarmScene() {
    if (!storage || !writesWarmCache || !confirmedGlobal) return;
    let next: string | null = null;
    if (!state.scenesDisabled && isSceneRef(confirmedGlobal.scene)) {
      const scene = sceneOfAnyCatalog(confirmedGlobal.scene);
      // Before a catalog is read, the scene kept at the last start stays if it is still the one selected.
      const kept = scene === undefined ? (warm?.scene?.ref === confirmedGlobal.scene ? warm.scene : null) : scene?.trusted ? sceneWithoutAssets(scene) : null;
      if (kept) {
        const { ref, id, scope, name, fill, appearance, surface } = kept;
        next = JSON.stringify({ global: confirmedGlobal, scene: { ref, id, scope, name, fill, appearance, surface } });
      }
    }
    if (next === warmText) return;
    warmText = next;
    try { if (next === null) storage.removeItem(sceneWarmCacheKey); else if (storage.getItem(sceneWarmCacheKey) !== next) storage.setItem(sceneWarmCacheKey, next); }
    catch { /* The next start reads the host instead. */ }
  }
  function forgetWarmScene() {
    warm = null;
    if (!storage || !writesWarmCache) return;
    warmText = null;
    try { storage.removeItem(sceneWarmCacheKey); } catch { /* Nothing was kept. */ }
  }

  // The layers of a context as the host last answered, with what the window asked to change and the host has not
  // confirmed yet: a control shows its new value at once, and goes back to the confirmed one when the write fails.
  function withWrites(entry: ContextEntry): SceneLayers {
    let layers = entry.confirmed;
    for (const queue of writes.values()) for (const change of [queue.sent, queue.waiting]) {
      if (!change) continue;
      const spaceId = change.spaceId ?? queue.context.spaceId, projectId = change.projectId ?? queue.context.projectId, sessionId = change.sessionId ?? queue.context.sessionId;
      if (change.target === "global") {
        const global = layers.global;
        layers = { ...layers, global: { ...global, scene: change.scene ?? global.scene, matchSceneTheme: change.matchSceneTheme ?? global.matchSceneTheme,
          motion: isSceneMotion(change.motion) ? change.motion : global.motion, customOpacity: change.customOpacity ?? global.customOpacity,
          timelineOpacity: change.timelineOpacity ?? global.timelineOpacity, promptOpacity: change.promptOpacity ?? global.promptOpacity } };
      } else if (change.target === "space" && spaceId !== null && spaceId === entry.context.spaceId) layers = { ...layers, space: readScopedAppearance(change.appearance) };
      else if (change.target === "project-user" && projectId !== null && projectId === entry.context.projectId) layers = { ...layers, projectUser: readScopedAppearance(change.appearance) };
      else if (change.target === "project-repo" && projectId !== null && projectId === entry.context.projectId) layers = { ...layers, projectRepo: readScopedAppearance(change.appearance) };
      else if (change.target === "session" && sessionId !== null && sessionId === entry.context.sessionId) layers = { ...layers, sessionPreview: change.scene === undefined ? layers.sessionPreview : change.scene };
    }
    return layers;
  }
  function showWrites() {
    for (const entry of contexts.values()) entry.state = { ...entry.state, layers: withWrites(entry) };
    notify();
  }

  const statusUnavailable: SceneStatusResponse = { status: "unavailable", message: null };
  const revisionOf = (layers: SceneLayers, target: SceneSelectionTarget) => target === "global" ? layers.revisions.global : target === "space" ? layers.revisions.space
    : target === "project-user" ? layers.revisions.projectUser : target === "project-repo" ? layers.revisions.projectRepo : null;

  // Sends the writes of a scope one after the other. The first goes with the revision of the layers the user changed;
  // each next one with the revision the host gives after the one before, so that a slider that moves many times never
  // refuses its own values, while a change made elsewhere is still refused.
  async function drain(queue: WriteQueue) {
    queue.running = true;
    const entry = entryOf(queue.context);
    // The layers of the context are read while the scope is written, whatever shows them.
    entry.watchers++;
    try {
      while (queue.waiting) {
        const change = queue.sent = queue.waiting, settle = queue.settle, host = state.epoch;
        queue.waiting = null; queue.settle = [];
        let reply: SceneStatusResponse = statusUnavailable;
        if (host) {
          if (queue.base === undefined && (!entry.state.loaded || entry.reader.dirty || entry.reader.reading)) await (entry.reader.reading ?? readLayers(entry));
          const expectedRevision = queue.base !== undefined ? queue.base : revisionOf(entry.confirmed, change.target);
          try {
            reply = state.epoch !== host || writes.get(queue.key) !== queue || (change.target !== "session" && (!expectedRevision || entry.state.status !== "ok")) ? statusUnavailable : await api!.setSelection({ expectedEpoch: host, target: change.target, scene: change.scene ?? null, matchSceneTheme: change.matchSceneTheme ?? null,
              motion: change.motion ?? null, customOpacity: change.customOpacity ?? null, timelineOpacity: change.timelineOpacity ?? null, promptOpacity: change.promptOpacity ?? null,
              appearance: change.appearance ?? null, spaceId: change.spaceId ?? queue.context.spaceId, projectId: change.projectId ?? queue.context.projectId,
              sessionId: change.sessionId ?? queue.context.sessionId, expectedRevision: expectedRevision ?? null }, { timeoutMilliseconds: 20_000 });
          } catch { reply = { status: "failed", message: null }; }
        }
        queue.base = undefined;
        if (state.epoch !== host || writes.get(queue.key) !== queue) { for (const resolve of [...settle, ...queue.settle]) resolve(statusUnavailable); return; }
        if (reply.status !== "ok") {
          // Refused or failed: the controls go back to what the host confirmed at once, and what was asked after it,
          // of values the host never had, goes with it.
          const dropped = queue.settle;
          queue.sent = null; queue.waiting = null; queue.settle = [];
          showWrites();
          for (const resolve of dropped) resolve(reply);
        }
        // The layers of the context are read before the next write of the scope, which goes with their new revision;
        // the other panes and the catalogs are read again with the burst.
        invalidate({ layers: true, catalogs: reply.status === "ok" });
        await refreshLayers(entry);
        if (state.epoch !== host || writes.get(queue.key) !== queue) { for (const resolve of [...settle, ...queue.settle]) resolve(statusUnavailable); return; }
        queue.sent = null;
        showWrites();
        for (const resolve of settle) resolve(reply);
      }
    } finally {
      entry.watchers = Math.max(0, entry.watchers - 1);
      queue.running = false;
      if (writes.get(queue.key) === queue) writes.delete(queue.key);
    }
  }
  const writeKey = (context: SceneContext, change: SceneSelectionChange) => change.target === "global" ? "global"
    : change.target === "space" ? `space\u0000${change.spaceId ?? context.spaceId ?? ""}` : change.target === "session" ? `session\u0000${change.sessionId ?? context.sessionId ?? ""}`
    : `${change.target}\u0000${change.projectId ?? context.projectId ?? ""}`;

  function change<T extends { status: string }>(call: (host: string) => Promise<T>, unavailable: T): Promise<T> {
    const host = state.epoch;
    if (!host || !available) return Promise.resolve(unavailable);
    return call(host).then(reply => { if (reply.status === "ok") { wake(); invalidate({ layers: true, catalogs: true }); } return reply; },
      () => ({ ...unavailable, status: "failed" }));
  }

  return {
    subscribe(listener: () => void) { listeners.add(listener); return () => { listeners.delete(listener); }; },
    getSnapshot: () => state,
    /** The picker's preview store. */
    preview: previewStore,
    /**
     * Listens to one host until the returned function is called. The hint is what the boot status says: a host with no
     * scene configured, or with the scenes disabled, is only listened to, and nothing is read of it until {@link wake}.
     */
    connect(hostEpoch: string, hint: ScenesBootHint = {}) {
      abort?.abort();
      const controller = new AbortController();
      abort = controller;
      const scenesDisabled = hint.scenesDisabled === true;
      state = { ...state, epoch: available ? hostEpoch : null, scenesDisabled, scenesDisabledByFlag: false, active: available && (wanted || (hint.scenesConfigured === true && !scenesDisabled)) };
      previewStore.set(null);
      confirmedGlobal = null; warmText = undefined;
      // The scene of the last start is shown before the host answers, where the host has a scene to answer with.
      if (hint.scenesConfigured === true && !scenesDisabled && storage) warm = readSceneWarmCache(() => storage.getItem(sceneWarmCacheKey));
      else forgetWarmScene();
      for (const entry of contexts.values()) { supersede(entry.reader); entry.confirmed = initialLayers(); entry.state = { loaded: false, status: "", layers: entry.confirmed }; }
      for (const entry of catalogs.values()) { supersede(entry.reader); entry.catalog = emptyCatalog; }
      writes.clear();
      if (available) {
        for (const entry of contexts.values()) if (entry.watchers > 0) void readLayers(entry);
        for (const entry of catalogs.values()) if (entry.subscribers > 0) void readCatalog(entry);
        void watch(hostEpoch, controller.signal);
      }
      notify();
      return () => {
        controller.abort();
        if (abort !== controller) return;
        abort = null;
        if (coalesce !== null) { timers.clear(coalesce); coalesce = null; }
        if (reportTimer !== null) { timers.clear(reportTimer); reportTimer = null; }
        lastReport = ""; lastRequest = null;
        if (state.epoch === hostEpoch) { state = { ...state, epoch: null, active: false }; notify(); }
      };
    },
    /**
     * The user opened something that shows the scenes (Settings › Appearance, the picker, the appearance of a space or
     * of a project): the hub reads the host from now on, whatever the boot status said.
     */
    wake() { wanted = true; wake(); },
    /** A pane shows a context: its layers are read, and read again when the host says they changed. */
    watchContext(context: SceneContext) {
      const entry = entryOf(context);
      entry.watchers++;
      if (!entry.state.loaded || entry.reader.dirty) void readLayers(entry);
      return () => { entry.watchers = Math.max(0, entry.watchers - 1); };
    },
    /** The layers of a context as last read; the warm cache or nothing before the host answers. */
    layersOf: (context: SceneContext): SceneContextState => contexts.get(sceneContextKey(context))?.state ?? { loaded: false, status: "", layers: initialLayers() },
    /** The catalog of a context as last read; empty before it is asked for. */
    catalogOf: (spaceId: string | null, projectId: string | null): SceneCatalog => catalogs.get(catalogKey(spaceId, projectId))?.catalog ?? emptyCatalog,
    /**
     * Something shows the catalog of a context (the picker, a pane whose layers name a scene) until the returned
     * function is called: it is read, and read again when the host says it changed. A catalog nothing shows is not read.
     */
    watchCatalog(spaceId: string | null, projectId: string | null) {
      const entry = catalogEntry(spaceId, projectId);
      entry.subscribers++;
      if (!entry.catalog.loaded || entry.reader.dirty) void readCatalog(entry);
      return () => { entry.subscribers = Math.max(0, entry.subscribers - 1); };
    },
    /** The scene a reference names for a context: of its catalog once read, else of the warm cache. */
    lookup(spaceId: string | null, projectId: string | null): (ref: string) => Scene | null {
      const catalog = catalogs.get(catalogKey(spaceId, projectId))?.catalog;
      return ref => catalog?.loaded ? catalog.byRef.get(ref.toLowerCase()) ?? null : warm?.scene?.ref === ref ? warm.scene : null;
    },
    /** Whether the catalog of a context has been read: before, a scene that is not found is not missing yet. */
    catalogReady: (spaceId: string | null, projectId: string | null) => catalogs.get(catalogKey(spaceId, projectId))?.catalog.loaded === true,
    /** Reads the layers and the catalogs again. */
    refresh() { invalidate({ layers: true, catalogs: true }); },
    /**
     * Changes a selection. The layers show the change at once. The writes of one scope go one after the other, each with
     * the revision the host gave after the one before; what is asked while one is sent is merged into the next. A write
     * the host refuses (another window changed the scope meanwhile) or fails puts the confirmed values back.
     */
    setSelection(context: SceneContext, request: SceneSelectionChange): Promise<SceneStatusResponse> {
      if (!state.epoch || !available) return Promise.resolve(statusUnavailable);
      wanted = true; wake();
      const key = writeKey(context, request);
      let queue = writes.get(key);
      if (!queue) { queue = { key, context, sent: null, waiting: null, base: undefined, settle: [], running: false }; writes.set(key, queue); }
      const target = queue;
      if (target.waiting) target.waiting = mergeChanges(target.waiting, request);
      else {
        target.waiting = request;
        // The change is of the layers the user sees: of the write in flight when there is one (its revision is read
        // after it), else of the layers as the host last answered. Layers that were not read yet are read first.
        const entry = entryOf(target.context);
        target.base = target.sent || !entry.state.loaded ? undefined : revisionOf(entry.confirmed, request.target);
      }
      showWrites();
      return new Promise(resolve => { target.settle.push(resolve); if (!target.running) void drain(target); });
    },
    /**
     * Disables every scene, whatever is selected at any scope (the safe reset), or enables them again. Nothing that is
     * selected is erased. A window started with `--no-scenes` cannot enable them: the answer is `disabled_by_flag`.
     */
    async setDisabled(disabled: boolean): Promise<SceneStatusResponse> {
      const host = state.epoch;
      if (!host || !available) return statusUnavailable;
      let reply: SceneStatusResponse;
      try { reply = await api!.setDisabled({ expectedEpoch: host, disabled }, { timeoutMilliseconds: 20_000 }); } catch { reply = { status: "failed", message: null }; }
      if (state.epoch !== host) return reply;
      if (reply.status === "ok") {
        state = { ...state, scenesDisabled: disabled };
        if (disabled) { previewStore.set(null); forgetWarmScene(); }
        wanted = true; wake();
        invalidate({ layers: true, catalogs: true });
        notify();
      } else if (reply.status === "disabled_by_flag") { state = { ...state, scenesDisabled: true, scenesDisabledByFlag: true }; notify(); }
      return reply;
    },
    approve: (request: Omit<SceneApproveRequest, "expectedEpoch">) => change(host => api!.approve({ expectedEpoch: host, ...request }, { timeoutMilliseconds: 20_000 }), statusUnavailable),
    shaderSource(request: Omit<SceneIdRequest, "expectedEpoch">): Promise<SceneShaderSourceResponse> {
      const host = state.epoch;
      if (!host || !available) return Promise.resolve({ status: "unavailable", source: null, sha256: null, message: null });
      return api!.shaderSource({ expectedEpoch: host, ...request }, { timeoutMilliseconds: 20_000 }).catch(() => ({ status: "failed", source: null, sha256: null, message: null }));
    },
    duplicate: (request: Omit<SceneDuplicateRequest, "expectedEpoch">): Promise<SceneDuplicateResponse> =>
      change(host => api!.duplicate({ expectedEpoch: host, ...request }, { timeoutMilliseconds: 30_000 }), { status: "unavailable", sceneRef: null, message: null }),
    delete: (request: Omit<SceneIdRequest, "expectedEpoch">) => change(host => api!.delete({ expectedEpoch: host, ...request }, { timeoutMilliseconds: 30_000 }), statusUnavailable),
    reveal(request: Omit<SceneIdRequest, "expectedEpoch">): Promise<SceneStatusResponse> {
      const host = state.epoch;
      if (!host || !available) return Promise.resolve(statusUnavailable);
      return api!.reveal({ expectedEpoch: host, ...request }, { timeoutMilliseconds: 15_000 }).catch(() => ({ status: "failed", message: null }));
    },
    capturePreview: (request: Omit<Parameters<ScenesApi["capturePreview"]>[0], "expectedEpoch">) =>
      change(host => api!.capturePreview({ expectedEpoch: host, ...request }, { timeoutMilliseconds: 120_000 }), statusUnavailable),
    reportEffective,
    /** The host the hub listens to; null while it listens to none. */
    hostEpoch: () => state.epoch,
    /** Whether the bundle has the scenes service and the window has a host: the scenes can be chosen, or enabled again. */
    available: () => available && state.epoch !== null,
  };
}
