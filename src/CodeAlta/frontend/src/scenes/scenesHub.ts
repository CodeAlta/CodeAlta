// The page's link to the scenes of the host: the layers of each context a pane shows (its space, project and session),
// the catalog of each context, the picker's preview, and the calls that change a selection. Lazy by design: nothing is
// asked of the host until a pane asks for its layers, and the catalog (with its thumbnails) is read only when a layer
// names a scene or the picker opens. A window started without scenes asks for nothing at all.
import type { SceneApproveRequest, SceneDuplicateRequest, SceneDuplicateResponse, SceneEffectiveReportRequest, SceneIdRequest, SceneProblemDto, SceneSelectionRequest,
  SceneShaderSourceResponse, SceneStatusResponse, scenes as scenesService } from "#neoastra";
import type { SceneBaseline } from "./sceneResolution";
import { defaultGlobalScenePreferences, emptySceneLayers, isSceneRef, readGlobalScenePreferences, readScene, readSceneLayers, sceneNone, sceneWarmCacheKey, type EffectiveAppearance,
  type GlobalScenePreferences, type Scene, type SceneLayers, type ScenePreview } from "./sceneTypes";

export type ScenesApi = Pick<typeof scenesService, "list" | "resolve" | "setSelection" | "approve" | "shaderSource" | "duplicate" | "delete" | "reveal" | "capturePreview" | "reportEffective" | "watch">;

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
  /** The window started with `--no-scenes`: nothing is read or shown. */
  scenesDisabled: boolean;
  /** Grows with every change: the panes read their layers and catalogs again. */
  revision: number;
}>;

/** What the picker shows in the window while open; nothing of it is saved. */
export type ScenePreviewStore = Readonly<{ get: () => ScenePreview | null; set: (preview: ScenePreview | null) => void; subscribe: (listener: () => void) => () => void }>;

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

/** Reads the warm cache of the window; null for none, or one that cannot be read. */
export function readSceneWarmCache(read: () => string | null): SceneWarmCache | null {
  try {
    const value = JSON.parse(read() ?? "null") as { global?: unknown; scene?: unknown } | null;
    if (!value || typeof value !== "object") return null;
    const global = readGlobalScenePreferences(value.global as Parameters<typeof readGlobalScenePreferences>[0]);
    const scene = value.scene && typeof value.scene === "object" ? readScene(value.scene as Parameters<typeof readScene>[0]) : null;
    return { global, scene: scene && isSceneRef(scene.ref) && scene.ref === global.scene ? scene : null };
  } catch { return null; }
}

/**
 * Creates the hub. `api` may be absent (a window whose bundle has no scenes service): the hub then says every context
 * shows no scene, and asks nothing.
 */
export function createScenesHub(api: ScenesApi | undefined, options: Readonly<{ timers?: Timers; storage?: Pick<Storage, "getItem" | "setItem" | "removeItem"> | null }> = {}) {
  const timers = options.timers ?? defaultTimers;
  const storage = options.storage === undefined ? (typeof localStorage === "undefined" ? null : localStorage) : options.storage;
  const available = !!api && typeof api.resolve === "function";
  let state: ScenesHubState = { epoch: null, scenesDisabled: false, revision: 0 };
  const listeners = new Set<() => void>();
  const notify = () => { state = { ...state, revision: state.revision + 1 }; for (const listener of [...listeners]) listener(); };
  const contexts = new Map<string, { context: SceneContext; watchers: number; state: SceneContextState; reading: Promise<void> | null }>();
  const catalogs = new Map<string, { catalog: SceneCatalog; reading: Promise<SceneCatalog> | null; wanted: boolean }>();
  let warm: SceneWarmCache | null = null;
  let abort: AbortController | null = null;
  let coalesce: unknown = null;
  let pending = { layers: false, catalogs: false };

  // The picker's preview: a store of its own, so that only what shows it listens while a slider moves.
  let preview: ScenePreview | null = null;
  const previewListeners = new Set<() => void>();
  const previewStore: ScenePreviewStore = {
    get: () => preview,
    set: next => { if (next === preview) return; preview = next; for (const listener of [...previewListeners]) listener(); notify(); },
    subscribe: listener => { previewListeners.add(listener); return () => { previewListeners.delete(listener); }; },
  };

  const initialLayers = (): SceneLayers => warm ? { ...emptySceneLayers, global: warm.global } : emptySceneLayers;
  function entryOf(context: SceneContext) {
    const key = sceneContextKey(context);
    let entry = contexts.get(key);
    if (!entry) { entry = { context, watchers: 0, state: { loaded: false, status: "", layers: initialLayers() }, reading: null }; contexts.set(key, entry); }
    return entry;
  }

  async function readLayers(entry: ReturnType<typeof entryOf>): Promise<void> {
    const host = state.epoch;
    if (!host || !available || state.scenesDisabled) return;
    if (entry.reading) return entry.reading;
    entry.reading = (async () => {
      try {
        const reply = await api!.resolve({ expectedEpoch: host, spaceId: entry.context.spaceId, projectId: entry.context.projectId, sessionId: entry.context.sessionId }, { timeoutMilliseconds: 15_000 });
        if (state.epoch !== host) return;
        if (reply.scenesDisabled && !state.scenesDisabled) state = { ...state, scenesDisabled: true };
        entry.state = reply.status === "ok" ? { loaded: true, status: "ok", layers: readSceneLayers(reply) } : { ...entry.state, loaded: true, status: reply.status };
      } catch { if (state.epoch === host) entry.state = { ...entry.state, loaded: true, status: "failed" }; }
      finally { entry.reading = null; notify(); }
    })();
    return entry.reading;
  }

  function catalogEntry(spaceId: string | null, projectId: string | null) {
    const key = catalogKey(spaceId, projectId);
    let entry = catalogs.get(key);
    if (!entry) { entry = { catalog: emptyCatalog, reading: null, wanted: false }; catalogs.set(key, entry); }
    return entry;
  }

  function readCatalog(spaceId: string | null, projectId: string | null): Promise<SceneCatalog> {
    const entry = catalogEntry(spaceId, projectId);
    entry.wanted = true;
    const host = state.epoch;
    if (!host || !available || state.scenesDisabled) return Promise.resolve(entry.catalog);
    if (entry.reading) return entry.reading;
    entry.reading = (async () => {
      try {
        const reply = await api!.list({ expectedEpoch: host, spaceId, projectId }, { timeoutMilliseconds: 20_000 });
        if (state.epoch !== host) return entry.catalog;
        if (reply.status === "ok") {
          const scenes = reply.scenes.map(readScene);
          entry.catalog = { loaded: true, status: "ok", scenes, byRef: new Map(scenes.map(scene => [scene.ref, scene])),
            problems: reply.problems.map((problem: SceneProblemDto) => ({ scope: problem.scope, sceneId: problem.sceneId, path: problem.path, message: problem.message })), globalDirectory: reply.globalDirectory ?? null };
        } else entry.catalog = { ...entry.catalog, loaded: true, status: reply.status };
        if (reply.scenesDisabled && !state.scenesDisabled) state = { ...state, scenesDisabled: true };
      } catch { if (state.epoch === host) entry.catalog = { ...entry.catalog, loaded: true, status: "failed" }; }
      finally { entry.reading = null; notify(); }
      return entry.catalog;
    })();
    return entry.reading;
  }

  // The invalidations of a burst (a resync, several files written) are read once.
  function invalidate(what: Partial<typeof pending>) {
    pending = { layers: pending.layers || !!what.layers, catalogs: pending.catalogs || !!what.catalogs };
    if (coalesce !== null) return;
    coalesce = timers.set(() => {
      coalesce = null;
      const wanted = pending; pending = { layers: false, catalogs: false };
      if (wanted.catalogs) for (const [key, entry] of catalogs) if (entry.wanted) { const [spaceId, projectId] = key.split("\u0000"); void readCatalog(spaceId || null, projectId || null); }
      if (wanted.layers) for (const entry of contexts.values()) if (entry.watchers > 0) void readLayers(entry);
    }, sceneCoalesceMilliseconds);
  }

  async function watch(host: string, signal: AbortSignal) {
    while (!signal.aborted && state.epoch === host) {
      try {
        const events = await api!.watch({ expectedEpoch: host }, { signal });
        for await (const event of events) {
          if (signal.aborted) return;
          switch (event.kind) {
            case "ready": break;
            case "catalog": invalidate({ catalogs: true, layers: true }); break;
            case "trust": case "resync": invalidate({ catalogs: true, layers: true }); break;
            default: invalidate({ layers: true }); break;
          }
        }
      } catch { /* Listened to again below. */ }
      if (signal.aborted || state.epoch !== host) return;
      await new Promise<void>(resolve => { const timer = timers.set(resolve, sceneReconnectMilliseconds); signal.addEventListener("abort", () => { timers.clear(timer); resolve(); }, { once: true }); });
    }
  }

  // What the active pane shows, told to the host once it settles: `alta scene current` reads it.
  let reportTimer: unknown = null;
  let lastReport = "";
  function reportEffective(context: SceneContext, effective: EffectiveAppearance, baseline: SceneBaseline, systemDark: boolean) {
    const host = state.epoch;
    if (!host || !available || state.scenesDisabled) return;
    const request: Omit<SceneEffectiveReportRequest, "expectedEpoch"> = {
      sessionId: context.sessionId, spaceId: context.spaceId, projectId: context.projectId,
      sceneRef: effective.sceneRef ?? sceneNone, sceneName: effective.scene?.name ?? null, sceneSource: effective.sceneSource === "none" || effective.sceneSource === "scene" || effective.sceneSource === "baseline" ? "global" : effective.sceneSource,
      matchSceneTheme: effective.matchSceneTheme, theme: effective.theme, darker: effective.darker, colorScheme: effective.colorScheme, motion: effective.motion,
      customOpacity: effective.customOpacity, timelineOpacity: effective.timelineOpacity, promptOpacity: effective.promptOpacity,
      baselineTheme: baseline.theme === "system" ? (systemDark ? "dark" : "light") : baseline.theme, baselineDarker: baseline.darker, baselineColorScheme: baseline.colorScheme,
    };
    const text = JSON.stringify(request);
    if (text === lastReport) return;
    lastReport = text;
    if (reportTimer !== null) timers.clear(reportTimer);
    reportTimer = timers.set(() => {
      reportTimer = null;
      if (state.epoch !== host) return;
      void api!.reportEffective({ expectedEpoch: host, ...request }, { timeoutMilliseconds: 8_000 }).catch(() => { /* The host computes it itself then. */ });
    }, sceneReportMilliseconds);
    rememberWarmScene(effective);
  }

  // The global scene of the main window is kept for the next start; a window without one forgets it.
  function rememberWarmScene(effective: EffectiveAppearance) {
    if (!storage || state.scenesDisabled) return;
    try {
      if (effective.scene && effective.sceneSource === "global") {
        const global = contexts.values().next().value?.state.layers.global ?? defaultGlobalScenePreferences;
        const next: SceneWarmCache = { global: { ...global, scene: effective.scene.ref }, scene: effective.scene };
        const text = JSON.stringify(next);
        if (storage.getItem(sceneWarmCacheKey) !== text) storage.setItem(sceneWarmCacheKey, text);
      } else if (effective.sceneSource === "global" || effective.sceneSource === "none") storage.removeItem(sceneWarmCacheKey);
    } catch { /* The next start reads the host instead. */ }
  }

  function change<T extends { status: string }>(call: (host: string) => Promise<T>, unavailable: T): Promise<T> {
    const host = state.epoch;
    if (!host || !available) return Promise.resolve(unavailable);
    return call(host).then(reply => { if (reply.status === "ok") invalidate({ layers: true, catalogs: true }); return reply; },
      () => ({ ...unavailable, status: "failed" }));
  }
  const statusUnavailable: SceneStatusResponse = { status: "unavailable", message: null };

  return {
    subscribe(listener: () => void) { listeners.add(listener); return () => { listeners.delete(listener); }; },
    getSnapshot: () => state,
    /** The picker's preview store. */
    preview: previewStore,
    /** Listens to one host until the returned function is called. `scenesDisabled` is what the boot status says. */
    connect(hostEpoch: string, scenesDisabled = false) {
      abort?.abort();
      const controller = new AbortController();
      abort = controller;
      state = { ...state, epoch: available ? hostEpoch : null, scenesDisabled };
      warm = scenesDisabled || !storage ? null : readSceneWarmCache(() => storage.getItem(sceneWarmCacheKey));
      for (const entry of contexts.values()) entry.state = { loaded: false, status: "", layers: initialLayers() };
      for (const entry of catalogs.values()) entry.catalog = emptyCatalog;
      if (available && !scenesDisabled) {
        for (const entry of contexts.values()) if (entry.watchers > 0) void readLayers(entry);
        void watch(hostEpoch, controller.signal);
      }
      notify();
      return () => {
        controller.abort();
        if (abort === controller) abort = null;
        if (coalesce !== null) { timers.clear(coalesce); coalesce = null; }
        if (reportTimer !== null) { timers.clear(reportTimer); reportTimer = null; }
        lastReport = "";
        if (state.epoch === hostEpoch) { state = { ...state, epoch: null }; notify(); }
      };
    },
    /** A pane shows a context: its layers are read, and read again when the host says they changed. */
    watchContext(context: SceneContext) {
      const entry = entryOf(context);
      entry.watchers++;
      if (!entry.state.loaded) void readLayers(entry);
      return () => { entry.watchers = Math.max(0, entry.watchers - 1); };
    },
    /** The layers of a context as last read; the warm cache or nothing before the host answers. */
    layersOf: (context: SceneContext): SceneContextState => contexts.get(sceneContextKey(context))?.state ?? { loaded: false, status: "", layers: initialLayers() },
    /** The catalog of a context as last read; empty before it is asked for. */
    catalogOf: (spaceId: string | null, projectId: string | null): SceneCatalog => catalogs.get(catalogKey(spaceId, projectId))?.catalog ?? emptyCatalog,
    /** Reads the catalog of a context once; the picker and a pane whose layers name a scene ask for it. */
    ensureCatalog(spaceId: string | null, projectId: string | null): Promise<SceneCatalog> {
      const entry = catalogEntry(spaceId, projectId);
      return entry.catalog.loaded || entry.reading ? (entry.reading ?? Promise.resolve(entry.catalog)) : readCatalog(spaceId, projectId);
    },
    /** The scene a reference names for a context: of its catalog once read, else of the warm cache. */
    lookup(spaceId: string | null, projectId: string | null): (ref: string) => Scene | null {
      const catalog = catalogs.get(catalogKey(spaceId, projectId))?.catalog;
      return ref => catalog?.loaded ? catalog.byRef.get(ref) ?? null : warm?.scene?.ref === ref ? warm.scene : null;
    },
    /** Whether the catalog of a context has been read: before, a scene that is not found is not missing yet. */
    catalogReady: (spaceId: string | null, projectId: string | null) => catalogs.get(catalogKey(spaceId, projectId))?.catalog.loaded === true,
    /** Reads the layers and the catalogs again. */
    refresh() { invalidate({ layers: true, catalogs: true }); },
    /**
     * Changes a selection. The revision of the layer last read goes with the request, so that a change made in another
     * window meanwhile is refused rather than overwritten; the layers of the context are applied at once and read again.
     */
    setSelection(context: SceneContext, request: SceneSelectionChange): Promise<SceneStatusResponse> {
      const entry = contexts.get(sceneContextKey(context));
      const revisions = entry?.state.layers.revisions;
      const expectedRevision = request.target === "global" ? revisions?.global : request.target === "space" ? revisions?.space : request.target === "project-user" ? revisions?.projectUser
        : request.target === "project-repo" ? revisions?.projectRepo : null;
      if (entry && request.target === "global") {
        const global = entry.state.layers.global;
        entry.state = { ...entry.state, layers: { ...entry.state.layers, global: { ...global, scene: request.scene ?? global.scene, matchSceneTheme: request.matchSceneTheme ?? global.matchSceneTheme,
          motion: request.motion === "auto" || request.motion === "on" || request.motion === "off" ? request.motion : global.motion, customOpacity: request.customOpacity ?? global.customOpacity,
          timelineOpacity: request.timelineOpacity ?? global.timelineOpacity, promptOpacity: request.promptOpacity ?? global.promptOpacity } } };
        notify();
      }
      return change(host => api!.setSelection({ expectedEpoch: host, target: request.target, scene: request.scene ?? null, matchSceneTheme: request.matchSceneTheme ?? null, motion: request.motion ?? null,
        customOpacity: request.customOpacity ?? null, timelineOpacity: request.timelineOpacity ?? null, promptOpacity: request.promptOpacity ?? null, appearance: request.appearance ?? null,
        spaceId: request.spaceId ?? context.spaceId, projectId: request.projectId ?? context.projectId, sessionId: request.sessionId ?? context.sessionId, expectedRevision: expectedRevision ?? null },
        { timeoutMilliseconds: 20_000 }), statusUnavailable);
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
    /** Whether the bundle has the scenes service and the host keeps scenes. */
    available: () => available && state.epoch !== null && !state.scenesDisabled,
  };
}
