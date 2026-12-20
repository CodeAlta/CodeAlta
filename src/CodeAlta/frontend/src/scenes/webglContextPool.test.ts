import assert from "node:assert/strict";
import test from "node:test";
import { backingSize, createFramePacingMonitor, createSceneContextPool, degradationSustainMilliseconds, maximumSceneContexts, releaseDebounceMilliseconds,
  type SceneCanvas, type SceneClient, type ScenePlatform } from "./webglContextPool";

// A window of the tests: frames and timers fire when the test says, contexts are plain objects.
function fakePlatform() {
  let now = 0, nextId = 1;
  const frames = new Map<number, (time: number) => void>();
  const timers = new Map<number, { callback: () => void; at: number }>();
  const lost: object[] = [];
  const restored: object[] = [];
  let created = 0, refuse = false, peak = 0;
  // A canvas keeps its context: given back after it was lost, as the browser does, until it is restored.
  const contexts = new Map<SceneCanvas, { lost: boolean }>();
  // The contexts that exist on the GPU at a moment, and the most there ever were.
  const live = () => [...contexts.values()].filter(context => !context.lost).length;
  const count = () => { peak = Math.max(peak, live()); };
  const platform: ScenePlatform = {
    now: () => now,
    requestFrame: callback => { const id = nextId++; frames.set(id, callback); return id; },
    cancelFrame: id => { frames.delete(id); },
    setTimer: (callback, milliseconds) => { const id = nextId++; timers.set(id, { callback, at: now + milliseconds }); return id; },
    clearTimer: timer => { timers.delete(timer as number); },
    createContext: canvas => { if (refuse) return null; let context = contexts.get(canvas); if (!context) { created++; context = { lost: false }; contexts.set(canvas, context); count(); } return context as unknown as WebGLRenderingContext; },
    loseContext: gl => { lost.push(gl); (gl as unknown as { lost: boolean }).lost = true; },
    isLost: gl => (gl as unknown as { lost: boolean }).lost,
    restoreContext: gl => { restored.push(gl); (gl as unknown as { lost: boolean }).lost = false; count(); },
  };
  return { platform, lost, restored, frames, timers,
    get created() { return created; }, set refuse(value: boolean) { refuse = value; },
    get live() { return live(); }, get peak() { return peak; },
    /** Whether every context ever made is lost now: nothing of the pool is left on the GPU. */
    get allLost() { return [...contexts.values()].every(context => context.lost); },
    /** Advances the clock, firing the timers that are due, then one frame if one is requested. */
    advance(milliseconds: number, frame = true) {
      now += milliseconds;
      for (const [id, timer] of [...timers]) if (timer.at <= now) { timers.delete(id); timer.callback(); }
      if (frame) this.fireFrame();
    },
    fireFrame() { const pending = [...frames]; frames.clear(); for (const [, callback] of pending) callback(now); },
    get pendingFrames() { return frames.size; }, get pendingTimers() { return timers.size; } };
}

function fakeCanvas(): SceneCanvas & { fire(type: string): void } {
  const listeners = new Map<string, Set<EventListener>>();
  return { width: 0, height: 0,
    addEventListener: (type: string, listener: EventListenerOrEventListenerObject) => { (listeners.get(type) ?? listeners.set(type, new Set()).get(type)!).add(listener as EventListener); },
    removeEventListener: (type: string, listener: EventListenerOrEventListenerObject) => { listeners.get(type)?.delete(listener as EventListener); },
    fire(type: string) { for (const listener of listeners.get(type) ?? []) listener({ type, preventDefault() { /* canceled */ } } as unknown as Event); } };
}

type Log = string[];
function client(id: string, log: Log, changes: Partial<Omit<SceneClient, "canvas">> = {}): SceneClient & { element: ReturnType<typeof fakeCanvas> } {
  const element = fakeCanvas();
  return { id, priority: "visible", focusedAt: 0, fps: 30, paused: false, visible: true,
    onGranted: () => log.push(`${id}:granted`), onRevoked: () => log.push(`${id}:revoked`), onFrame: (_gl, time) => log.push(`${id}:frame@${time.toFixed(3)}`), onDegraded: () => log.push(`${id}:degraded`),
    ...changes, canvas: () => element, element };
}

test("at most three contexts live, given to the picker, then the focused pane, then the visible panes by their last focus; the others wait", () => {
  const world = fakePlatform(), pool = createSceneContextPool(world.platform), log: Log = [];
  const panes = ["a", "b", "c", "d"].map((id, index) => client(id, log, { focusedAt: index }));
  const leave = panes.map(pane => pool.register(pane));
  assert.deepEqual([...pool.state().granted].sort(), ["b", "c", "d"], "the most recently focused panes get the slots");
  assert.deepEqual(pool.state().waiting, ["a"]);
  assert.equal(world.created - world.lost.length, maximumSceneContexts, "three contexts live, the one of the evicted pane was freed");
  // A focused pane outranks visible ones: the least recent of them is evicted at once.
  pool.register(client("focus", log, { priority: "focused" }));
  assert.deepEqual([...pool.state().granted].sort(), ["c", "d", "focus"]);
  assert.ok(log.includes("b:revoked"));
  // The picker outranks everything, and the eviction frees the context of the evicted pane.
  pool.register(client("picker", log, { priority: "picker" }));
  assert.deepEqual([...pool.state().granted].sort(), ["d", "focus", "picker"]);
  assert.equal(world.lost.length, 3, "a, b and c were evicted, each giving its context back");
  // A pane that gets the focus again takes a slot back from a plain visible one.
  pool.update("a", { focusedAt: 10 });
  assert.deepEqual([...pool.state().granted].sort(), ["a", "focus", "picker"]);
  // Leaving gives the context back at once, and the next in line gets it.
  leave[0]();
  assert.deepEqual([...pool.state().granted].sort(), ["d", "focus", "picker"]);
  pool.dispose();
  assert.deepEqual(pool.state().granted, []);
  assert.equal(world.allLost, true, "every context made was given back");
});

test("a hidden or paused pane keeps its context for the delay, then gives it back; shown again in time it keeps it, and registering twice is one registration", () => {
  const world = fakePlatform(), pool = createSceneContextPool(world.platform), log: Log = [];
  const pane = client("a", log);
  const leaveFirst = pool.register(pane);
  // StrictMode: the same client mounts again before its first cleanup runs. One entry; the context of the first
  // registration was freed, and the same canvas gives it back lost: it is asked back once the loss is known, and the
  // client gets it when it is restored.
  const leaveSecond = pool.register(pane);
  assert.deepEqual(pool.state().granted, ["a"]);
  assert.deepEqual([world.lost.length, world.restored.length], [1, 0], "the second registration replaces the first, whose context is freed");
  world.advance(0, false);
  assert.equal(world.restored.length, 1, "the restore is asked in a task of its own");
  pane.element.fire("webglcontextrestored");
  assert.deepEqual(log.slice(-1), ["a:granted"], "the client gets the restored context");
  leaveFirst();
  assert.deepEqual(pool.state().granted, ["a"], "the stale cleanup of the first registration leaves the second alone");
  pool.update("a", { visible: false });
  assert.deepEqual(pool.state().granted, ["a"], "hidden: the context is kept for a moment");
  assert.equal(world.pendingTimers, 1);
  world.advance(releaseDebounceMilliseconds / 2, false);
  pool.update("a", { visible: true });
  assert.equal(world.pendingTimers, 0, "shown again in time: no release");
  world.advance(releaseDebounceMilliseconds, false);
  assert.deepEqual(pool.state().granted, ["a"]);
  pool.update("a", { paused: true });
  world.advance(releaseDebounceMilliseconds, false);
  assert.deepEqual(pool.state().granted, [], "paused past the delay: released");
  assert.ok(log.includes("a:revoked"));
  assert.equal(pool.state().looping, false);
  pool.update("a", { paused: false });
  assert.deepEqual(pool.state().granted, ["a"], "resumed: a context again");
  leaveSecond();
  assert.deepEqual([pool.state().granted, world.pendingTimers, world.pendingFrames], [[], 0, 0], "nothing is left running");
});

test("never more than three contexts exist, the ones hidden or paused panes keep for the delay included: those go first, the lowest in the order before the others", () => {
  const world = fakePlatform(), pool = createSceneContextPool(world.platform), log: Log = [];
  const first = ["a", "b", "c"].map((id, index) => client(id, log, { focusedAt: index }));
  first.forEach(pane => pool.register(pane));
  assert.deepEqual([world.live, world.peak], [3, 3]);
  // The three panes are hidden (another tab is shown): each keeps its context for the delay, and nothing is given back yet.
  for (const pane of first) pool.update(pane.id, { visible: false });
  assert.deepEqual([[...pool.state().granted].sort(), world.live, world.pendingTimers], [["a", "b", "c"], 3, 3]);
  // The panes of the tab shown ask at once, within the delay: each takes the slot of a hidden pane, the least recently focused first.
  const second = ["d", "e"].map((id, index) => client(id, log, { focusedAt: 10 + index }));
  pool.register(second[0]);
  assert.deepEqual([[...pool.state().granted].sort(), world.live], [["b", "c", "d"], 3], "a, the lowest of the hidden panes, gave its slot");
  assert.ok(log.indexOf("a:revoked") < log.indexOf("d:granted"), "the context is taken back before the other one is made");
  pool.register(second[1]);
  assert.deepEqual([[...pool.state().granted].sort(), world.live], [["c", "d", "e"], 3]);
  // The picker opens too, and a paused pane is in the way: three still.
  pool.update("d", { paused: true });
  pool.register(client("picker", log, { priority: "picker" }));
  assert.deepEqual([[...pool.state().granted].sort(), world.live], [["d", "e", "picker"], 3], "the hidden pane goes before the paused one, which was focused later");
  pool.register(client("f", log, { priority: "focused", focusedAt: 20 }));
  assert.deepEqual([[...pool.state().granted].sort(), world.live], [["e", "f", "picker"], 3], "the paused pane gives its slot to a pane that draws");
  // A fourth pane that draws waits: nothing is kept for it to take.
  pool.register(client("g", log, { focusedAt: 5 }));
  assert.deepEqual([[...pool.state().granted].sort(), pool.state().waiting, world.live], [["e", "f", "picker"], ["g"], 3]);
  // A hidden pane that comes back within the delay, with its context gone, waits as any other.
  pool.update("c", { visible: true, focusedAt: 1 });
  assert.deepEqual([[...pool.state().granted].sort(), [...pool.state().waiting].sort()], [["e", "f", "picker"], ["c", "g"]]);
  world.advance(releaseDebounceMilliseconds, false);
  assert.equal(world.peak, maximumSceneContexts, `never more than three contexts at once: ${world.peak}`);
  pool.dispose();
  assert.deepEqual([world.live, world.allLost], [0, true]);
});

test("one frame loop serves every animated scene at its own rate, never above 30 a second, and stops when nothing animates", () => {
  const world = fakePlatform(), pool = createSceneContextPool(world.platform), log: Log = [];
  pool.register(client("fast", log, { fps: 60 }));
  pool.register(client("slow", log, { fps: 15 }));
  assert.equal(pool.state().looping, true);
  assert.equal(world.pendingFrames, 1, "one frame request for both scenes");
  for (let step = 0; step < 12; step++) world.advance(1000 / 60);
  const frames = (id: string) => log.filter(line => line.startsWith(`${id}:frame`)).length;
  assert.ok(frames("fast") >= 5 && frames("fast") <= 7, `60 fps asked, 30 given: ${frames("fast")} frames in 200 ms`);
  assert.ok(frames("slow") >= 2 && frames("slow") <= 4, `15 fps: ${frames("slow")} frames in 200 ms`);
  assert.equal(log.find(line => line.startsWith("fast:frame"))!, "fast:frame@0.000", "time starts at zero for each scene");
  pool.update("fast", { paused: true });
  pool.update("slow", { paused: true });
  assert.equal(pool.state().looping, false, "paused scenes ask for no frame");
  assert.equal(world.pendingFrames, 0);
  world.advance(releaseDebounceMilliseconds, false);
  assert.deepEqual([pool.state().granted, world.pendingTimers], [[], 0]);
  pool.dispose();
});

test("a context the browser loses is restored to its client, and a window that cannot keep up pauses its scenes once", () => {
  const world = fakePlatform(), pool = createSceneContextPool(world.platform), log: Log = [];
  const pane = client("a", log);
  pool.register(pane);
  pane.element.fire("webglcontextlost");
  assert.deepEqual(log, ["a:granted", "a:revoked"]);
  assert.deepEqual(pool.state().granted, ["a"], "the slot is kept while the browser restores the context");
  pane.element.fire("webglcontextrestored");
  assert.deepEqual(log.slice(-1), ["a:granted"]);
  // Frames twenty times slower than the target, for longer than the window of the monitor and its sustain: degraded, paused, said once.
  world.advance(1000 / 30);
  for (let step = 0; step < 8 + Math.ceil(degradationSustainMilliseconds / 700) + 4; step++) world.advance(700);
  assert.equal(log.filter(line => line === "a:degraded").length, 1);
  assert.equal(pool.state().degraded, true);
  assert.equal(pool.state().looping, false);
  world.advance(releaseDebounceMilliseconds, false);
  assert.deepEqual(pool.state().granted, [], "a degraded scene gives its context back");
  pool.resume();
  assert.deepEqual([pool.state().degraded, pool.state().granted], [false, ["a"]]);
  pool.dispose();
});

test("a platform without WebGL grants nothing and asks for no frame", () => {
  const world = fakePlatform();
  world.refuse = true;
  const pool = createSceneContextPool(world.platform), log: Log = [];
  const leave = pool.register(client("a", log));
  assert.deepEqual([pool.state().granted, pool.state().looping, log], [[], false, []]);
  leave();
  pool.dispose();
});

test("the backing canvas is capped at 1280 by 720 at a pixel ratio of at most 1, keeping the proportions of the pane", () => {
  assert.deepEqual(backingSize(800, 450, 1), { width: 800, height: 450, dpr: 1 });
  assert.deepEqual(backingSize(800, 450, 2), { width: 800, height: 450, dpr: 1 }, "a dense screen is drawn at one backing pixel per CSS pixel");
  assert.deepEqual(backingSize(800, 450, 0.75), { width: 600, height: 338, dpr: 0.75 });
  const wide = backingSize(1920, 1080, 1);
  assert.deepEqual([wide.width, wide.height], [1280, 720]);
  const tall = backingSize(600, 1600, 2);
  assert.deepEqual([tall.width, tall.height], [270, 720]);
  assert.deepEqual(backingSize(0, 0, NaN), { width: 1, height: 1, dpr: 1 });
});

test("the frame-pacing monitor speaks after the median interval stays past the factor for the sustain, and keeps quiet for a single slow frame", () => {
  const monitor = createFramePacingMonitor(33, { factor: 2.5, sustainMilliseconds: 3000, window: 8 });
  let now = 0;
  const run = (interval: number, count: number) => { let degraded = false; for (let step = 0; step < count; step++) { now += interval; degraded = monitor.sample(interval, now) || degraded; } return degraded; };
  assert.equal(run(33, 20), false);
  assert.equal(run(500, 1), false, "one slow frame is noise");
  assert.equal(run(33, 20), false);
  assert.equal(run(100, 8), false, "slow, but not for long enough yet");
  assert.equal(run(100, 30), true);
  monitor.reset();
  assert.equal(run(100, 8), false, "after a reset the sustain starts again");
});
