// The WebGL contexts of the scene backdrops of one window: at most three exist at a time, given to the picker first, then
// the focused pane, then the other visible panes by their last focus. One shared frame loop drives them at 30 frames per
// second at most, and stops (no timer, no frame request) when nothing animates. A pane that is hidden or paused keeps
// its context for a short delay while no other pane needs the slot, one that is unmounted gives it back at once. A
// context the browser loses is given again when it is restored; when the frames of the window fall far behind for
// seconds, every scene is paused and says so.

/** Who a slot is for, in the order the slots are given. */
export type SceneSlotPriority = "picker" | "focused" | "visible";
/** The most contexts a window keeps for its scenes. */
export const maximumSceneContexts = 3;
/** The most frames a scene draws in a second, whatever its own setting. */
export const maximumSceneFps = 30;
/** The longest backing canvas, in device pixels: a scene is upscaled by the browser past it. */
export const maximumBackingWidth = 1280;
export const maximumBackingHeight = 720;
/** The highest pixel ratio a backing canvas is drawn at: a backdrop sits under translucent surfaces, where more is not seen. */
export const maximumBackingDpr = 1;
/** How long a hidden or paused pane keeps its context, in case it is shown again at once; a pane that needs the slot takes it sooner. */
export const releaseDebounceMilliseconds = 500;
/** The frame-pacing monitor: intervals past this factor of the target, sustained this long, pause every scene. */
export const degradationFactor = 2.5;
export const degradationSustainMilliseconds = 3000;

/** The canvas a scene draws on: an element in the window, a plain object in the tests. */
export type SceneCanvas = Pick<HTMLCanvasElement, "width" | "height" | "addEventListener" | "removeEventListener">;

/** What the pool needs of the window; replaced by the tests. */
export type ScenePlatform = Readonly<{
  now(): number;
  requestFrame(callback: (time: number) => void): number;
  cancelFrame(id: number): void;
  setTimer(callback: () => void, milliseconds: number): unknown;
  clearTimer(timer: unknown): void;
  createContext(canvas: SceneCanvas): WebGLRenderingContext | null;
  /** Frees the resources of a context the pool no longer uses (`WEBGL_lose_context`). */
  loseContext(gl: WebGLRenderingContext): void;
  /** Whether a context is lost: a canvas gives its context back lost once the pool freed it, until it is restored. */
  isLost(gl: WebGLRenderingContext): boolean;
  /** Asks the browser to restore a lost context; `webglcontextrestored` follows, and the client is given the context then. */
  restoreContext(gl: WebGLRenderingContext): void;
}>;

/** A backdrop that asks for a context. */
export type SceneClient = Readonly<{
  id: string;
  /** The canvas to draw on, asked each time a context is given: a client gives a fresh one after its context was freed. */
  canvas: () => SceneCanvas | null;
  priority: SceneSlotPriority;
  /** When its pane was last focused: among visible panes, the most recent is served first. */
  focusedAt: number;
  /** Its frames per second, capped by the pool. */
  fps: number;
  /** Paused scenes draw no frame and give their context back after the delay. */
  paused: boolean;
  /** Hidden panes give their context back after the delay. */
  visible: boolean;
  /** The context is the client's: it compiles its program and uploads its textures here, and again after a restore. */
  onGranted(gl: WebGLRenderingContext): void;
  /** The context is taken away (hidden, evicted, lost): the client shows its static picture and drops what it created. */
  onRevoked(): void;
  /** One frame to draw. */
  onFrame(gl: WebGLRenderingContext, timeSeconds: number): void;
  /** The window could not keep up: the pool paused this scene, and the client says so once. */
  onDegraded(): void;
}>;

export type SceneClientUpdate = Partial<Pick<SceneClient, "priority" | "focusedAt" | "fps" | "paused" | "visible">>;

export type SceneContextPoolState = Readonly<{ granted: readonly string[]; waiting: readonly string[]; looping: boolean; degraded: boolean }>;

export type SceneContextPool = Readonly<{
  /** Registers a client; returns what unregisters it. Idempotent for the same id (StrictMode mounts twice). */
  register(client: SceneClient): () => void;
  update(id: string, changes: SceneClientUpdate): void;
  /** Ends a degradation: the scenes animate again. */
  resume(): void;
  state(): SceneContextPoolState;
  dispose(): void;
}>;

/** The size of a backing canvas for a box of the page: its pixel ratio capped, then its size, keeping its proportions. */
export function backingSize(cssWidth: number, cssHeight: number, devicePixelRatio: number): Readonly<{ width: number; height: number; dpr: number }> {
  const width = Math.max(1, Math.round(cssWidth)), height = Math.max(1, Math.round(cssHeight));
  let dpr = Math.min(maximumBackingDpr, Math.max(0.5, Number.isFinite(devicePixelRatio) && devicePixelRatio > 0 ? devicePixelRatio : 1));
  const scale = Math.min(1, maximumBackingWidth / (width * dpr), maximumBackingHeight / (height * dpr));
  dpr *= scale;
  return { width: Math.max(1, Math.round(width * dpr)), height: Math.max(1, Math.round(height * dpr)), dpr };
}

/**
 * Watches the intervals between frames of the shared loop: when the median of the last intervals stays past the target
 * by {@link degradationFactor} for {@link degradationSustainMilliseconds}, the window is overloaded (compositing, the GPU,
 * other work), and the scenes are paused rather than make it worse.
 */
export function createFramePacingMonitor(targetMilliseconds: number, options: Readonly<{ factor?: number; sustainMilliseconds?: number; window?: number }> = {}) {
  const factor = options.factor ?? degradationFactor, sustain = options.sustainMilliseconds ?? degradationSustainMilliseconds, size = options.window ?? 24;
  const intervals: number[] = [];
  let slowSince: number | null = null;
  return {
    /** Takes the interval of a frame at a time; true when the scenes should be paused. */
    sample(intervalMilliseconds: number, now: number): boolean {
      intervals.push(intervalMilliseconds);
      if (intervals.length > size) intervals.shift();
      if (intervals.length < Math.min(size, 8)) return false;
      const sorted = [...intervals].sort((left, right) => left - right);
      const median = sorted[sorted.length >> 1];
      if (median > targetMilliseconds * factor) { slowSince ??= now; return now - slowSince >= sustain; }
      slowSince = null;
      return false;
    },
    reset() { intervals.length = 0; slowSince = null; },
  };
}

const priorityRank: Readonly<Record<SceneSlotPriority, number>> = { picker: 0, focused: 1, visible: 2 };

type Entry = {
  client: SceneClient;
  gl: WebGLRenderingContext | null;
  /** The canvas the context was made on. */
  canvas: SceneCanvas | null;
  /** The context is lost; the slot is kept until it is restored or the client leaves. */
  lost: boolean;
  releaseTimer: unknown;
  restoreTimer: unknown;
  lastFrameAt: number;
  startedAt: number | null;
  listeners: { lost: (event: Event) => void; restored: () => void } | null;
};

/** Creates a pool over a platform; the window has one, made when the first scene asks for a context. */
export function createSceneContextPool(platform: ScenePlatform): SceneContextPool {
  const entries = new Map<string, Entry>();
  let frame: number | null = null;
  let lastTick: number | null = null;
  let degraded = false;
  let disposed = false;
  const pacing = createFramePacingMonitor(1000 / maximumSceneFps);

  const wants = (entry: Entry) => entry.client.visible && !entry.client.paused && !degraded;
  const animating = (entry: Entry) => !!entry.gl && !entry.lost && wants(entry);
  const order = (left: Entry, right: Entry) => priorityRank[left.client.priority] - priorityRank[right.client.priority] || right.client.focusedAt - left.client.focusedAt;

  // Asks the browser for a lost context back, in a task of its own: the browser allows a restore only once the loss
  // event has been dispatched and canceled, which is after the current task.
  function requestRestore(entry: Entry) {
    if (entry.restoreTimer !== null) return;
    entry.restoreTimer = platform.setTimer(() => {
      entry.restoreTimer = null;
      if (entry.gl && entry.lost && wants(entry)) platform.restoreContext(entry.gl);
    }, 0);
  }

  // Drops the context of an entry without telling the client: it already knows (the context was lost, or it replaced its canvas).
  function drop(entry: Entry) {
    if (entry.restoreTimer !== null) { platform.clearTimer(entry.restoreTimer); entry.restoreTimer = null; }
    if (entry.listeners && entry.canvas) {
      entry.canvas.removeEventListener("webglcontextlost", entry.listeners.lost);
      entry.canvas.removeEventListener("webglcontextrestored", entry.listeners.restored);
    }
    if (entry.gl) platform.loseContext(entry.gl);
    entry.gl = null; entry.canvas = null; entry.listeners = null; entry.lost = false;
  }

  function grant(entry: Entry) {
    const canvas = entry.client.canvas();
    if (!canvas) return;
    if (entry.gl && entry.canvas === canvas) return;
    // The client draws on another canvas now (it replaced the one whose context was freed or lost): a context is made there.
    if (entry.gl) drop(entry);
    const gl = platform.createContext(canvas);
    if (!gl) return;
    entry.gl = gl; entry.canvas = canvas; entry.lost = false; entry.startedAt = null; entry.lastFrameAt = -Infinity;
    const lost = (event: Event) => {
      // Canceling the event is what lets the browser restore the context.
      event.preventDefault();
      entry.lost = true;
      entry.client.onRevoked();
      if (wants(entry)) requestRestore(entry);
    };
    const restored = () => {
      if (!entry.gl) return;
      entry.lost = false; entry.startedAt = null; entry.lastFrameAt = -Infinity;
      entry.client.onGranted(entry.gl);
      schedule();
    };
    entry.listeners = { lost, restored };
    canvas.addEventListener("webglcontextlost", lost);
    canvas.addEventListener("webglcontextrestored", restored);
    // A canvas the pool freed before gives the same context back, lost: it is restored, and the client gets it then.
    if (platform.isLost(gl)) { entry.lost = true; requestRestore(entry); return; }
    entry.client.onGranted(gl);
  }

  function revoke(entry: Entry) {
    cancelRelease(entry);
    if (!entry.gl) return;
    const told = entry.lost;
    drop(entry);
    if (!told) entry.client.onRevoked();
  }

  function cancelRelease(entry: Entry) {
    if (entry.releaseTimer !== null) { platform.clearTimer(entry.releaseTimer); entry.releaseTimer = null; }
  }

  // Gives the slots to the candidates in order. Every context that exists counts against the three, the ones a hidden
  // or paused pane keeps for the delay included: a context is taken back before another one is made, never after.
  function arbitrate() {
    if (disposed) return;
    const candidates = [...entries.values()].filter(wants).sort(order);
    const chosen = new Set(candidates.slice(0, maximumSceneContexts));
    // A candidate below the three: evicted at once for a higher one.
    for (const entry of entries.values()) if (entry.gl && wants(entry) && !chosen.has(entry)) revoke(entry);
    // Hidden or paused panes keep their context only while the slots are not needed: the lowest in the order goes first.
    const kept = [...entries.values()].filter(entry => entry.gl && !wants(entry)).sort(order);
    let held = kept.length + [...chosen].filter(entry => entry.gl).length;
    const needed = [...chosen].filter(entry => !entry.gl).length;
    while (held + needed > maximumSceneContexts && kept.length > 0) { revoke(kept.pop()!); held--; }
    for (const entry of chosen) { cancelRelease(entry); grant(entry); }
    for (const entry of kept) {
      // Kept a moment, in case the pane comes back.
      if (entry.releaseTimer === null) entry.releaseTimer = platform.setTimer(() => { entry.releaseTimer = null; if (!wants(entry)) { revoke(entry); arbitrate(); } }, releaseDebounceMilliseconds);
    }
    schedule();
  }

  function schedule() {
    if (disposed) return;
    const needed = [...entries.values()].some(animating);
    if (!needed) { if (frame !== null) { platform.cancelFrame(frame); frame = null; } lastTick = null; pacing.reset(); return; }
    if (frame === null) frame = platform.requestFrame(tick);
  }

  function tick(time: number) {
    frame = null;
    if (disposed) return;
    const now = Number.isFinite(time) ? time : platform.now();
    if (lastTick !== null && pacing.sample(now - lastTick, now)) {
      degraded = true;
      for (const entry of entries.values()) if (entry.gl && !entry.lost && entry.client.visible && !entry.client.paused) entry.client.onDegraded();
      arbitrate();
      return;
    }
    lastTick = now;
    for (const entry of entries.values()) {
      if (!animating(entry)) continue;
      const interval = 1000 / Math.min(maximumSceneFps, Math.max(1, entry.client.fps));
      // A little under the interval: a frame that comes a millisecond early is not skipped to the next one.
      if (now - entry.lastFrameAt < interval - 2) continue;
      entry.lastFrameAt = now;
      entry.startedAt ??= now;
      try { entry.client.onFrame(entry.gl!, (now - entry.startedAt) / 1000); }
      catch (error) { console.error("[CodeAlta] scene frame failed", error); entry.client.onRevoked(); revoke(entry); }
    }
    schedule();
  }

  return {
    register(client) {
      if (disposed) return () => { /* Nothing to leave. */ };
      const existing = entries.get(client.id);
      if (existing) { revoke(existing); entries.delete(client.id); }
      const entry: Entry = { client, gl: null, canvas: null, lost: false, releaseTimer: null, restoreTimer: null, lastFrameAt: -Infinity, startedAt: null, listeners: null };
      entries.set(client.id, entry);
      arbitrate();
      return () => {
        if (entries.get(client.id) !== entry) return;
        revoke(entry);
        entries.delete(client.id);
        arbitrate();
      };
    },
    update(id, changes) {
      const entry = entries.get(id);
      if (!entry) return;
      entry.client = { ...entry.client, ...changes };
      arbitrate();
    },
    resume() { if (!degraded) return; degraded = false; pacing.reset(); arbitrate(); },
    state: () => ({ granted: [...entries.values()].filter(entry => entry.gl).map(entry => entry.client.id), waiting: [...entries.values()].filter(entry => !entry.gl && wants(entry)).map(entry => entry.client.id),
      looping: frame !== null, degraded }),
    dispose() {
      disposed = true;
      if (frame !== null) platform.cancelFrame(frame);
      frame = null;
      for (const entry of entries.values()) revoke(entry);
      entries.clear();
    },
  };
}

const contextAttributes: WebGLContextAttributes = { alpha: true, antialias: false, depth: false, stencil: false, premultipliedAlpha: true, preserveDrawingBuffer: false, powerPreference: "low-power" };

/** The platform of the window: the browser's frames, timers and WebGL. */
export const browserScenePlatform: ScenePlatform = {
  now: () => performance.now(),
  requestFrame: callback => requestAnimationFrame(callback),
  cancelFrame: id => cancelAnimationFrame(id),
  setTimer: (callback, milliseconds) => window.setTimeout(callback, milliseconds),
  clearTimer: timer => window.clearTimeout(timer as number),
  createContext: canvas => {
    try { return (canvas as HTMLCanvasElement).getContext("webgl", contextAttributes) as WebGLRenderingContext | null; } catch { return null; }
  },
  loseContext: gl => {
    try {
      if (gl.isContextLost()) return;
      // A loss whose event is not canceled can never be restored: the canvas cancels this one, so that the same canvas
      // can draw again when its pane comes back.
      (gl.canvas as HTMLCanvasElement).addEventListener("webglcontextlost", event => event.preventDefault(), { once: true });
      gl.getExtension("WEBGL_lose_context")?.loseContext();
    } catch { /* The context is gone already. */ }
  },
  isLost: gl => gl.isContextLost(),
  restoreContext: gl => { try { gl.getExtension("WEBGL_lose_context")?.restoreContext(); } catch { /* The browser restores it when it can, or the scene stays a picture. */ } },
};

let shared: SceneContextPool | null = null;
/** The pool of the window, made on first use: a window without an animated scene never has one. */
export function sceneContextPool(): SceneContextPool {
  return shared ??= createSceneContextPool(browserScenePlatform);
}
