import assert from "node:assert/strict";
import test from "node:test";
import type { SceneEffectiveReportRequest, SceneItemDto, SceneResolveResponse, SceneSelectionRequest, SceneStatusResponse, SceneWatchEvent, ScenesListResponse, ScopedAppearanceDto } from "#neoastra";
import { resolveEffectiveAppearance, type SceneBaseline } from "./sceneResolution";
import { emptySceneLayers, sceneWarmCacheKey, type GlobalScenePreferences, type Scene } from "./sceneTypes";
import { createScenesHub, readSceneWarmCache, sceneCoalesceMilliseconds, sceneReconnectMilliseconds, sceneReportMilliseconds, type SceneContext, type ScenesApi, type ScenesBootHint } from "./scenesHub";

const epoch = "host-1";
const settle = () => new Promise<void>(resolve => setImmediate(resolve));

// Timers the test moves by hand: what is due runs in order, and what it starts settles before the next one.
function fakeTimers() {
  let now = 0, next = 1;
  const waiting = new Map<number, { at: number; run: () => void }>();
  return {
    timers: { set: (run: () => void, milliseconds: number) => { const id = next++; waiting.set(id, { at: now + milliseconds, run }); return id; }, clear: (id: unknown) => { waiting.delete(id as number); } },
    async advance(milliseconds: number) {
      const until = now + milliseconds;
      for (;;) {
        await settle();
        const due = [...waiting].filter(([, timer]) => timer.at <= until).sort((first, second) => first[1].at - second[1].at)[0];
        if (!due) break;
        waiting.delete(due[0]); now = due[1].at; due[1].run();
      }
      now = until;
      await settle();
    },
  };
}

function fakeStorage(initial: Record<string, string> = {}) {
  const values = new Map(Object.entries(initial));
  return { values, getItem: (key: string) => values.get(key) ?? null, setItem: (key: string, value: string) => { values.set(key, value); }, removeItem: (key: string) => { values.delete(key); } };
}

const sceneItem = (ref: string, changes: Partial<SceneItemDto> = {}): SceneItemDto => {
  const rest = ref.slice(ref.indexOf(":") + 1);
  return { ref, id: rest.slice(rest.indexOf("/") + 1), scope: ref.slice(0, ref.indexOf(":")), scopeOwner: rest.includes("/") ? rest.slice(0, rest.indexOf("/")) : null,
    editable: false, inherited: false, trusted: true, customShaderSha256: null, contentStamp: "1", name: ref, description: null, author: null, category: "scenic", tags: [], fill: "#102030",
    previewUrl: `/_scenes/run-1/${rest}/preview.webp`, appearance: { preferredTheme: "dark", preferredDarker: null, preferredColorScheme: null, tone: "dark" },
    surface: { timelineOpacity: 80, promptOpacity: 86, promptBlur: 8 }, image: { url: `/_scenes/run-1/${rest}/image.webp`, fit: "cover", position: "50% 50%", opacity: 1, blur: 0 },
    shader: { preset: "aurora", mode: "overlay", shaderUrl: null, maskUrl: `/_scenes/run-1/${rest}/mask.png`, blendMode: "screen", speed: 1, intensity: 1, opacity: 1, fps: 30, stillTime: 2, uniforms: null }, ...changes };
};

type Held = { method: string; request: Record<string, unknown>; release: () => void };

// A host of the scenes: it answers from what it keeps, counts what it is asked, and can hold its answers. A held answer
// is the one of the moment it was asked: releasing it later gives what a slow host would have said.
function fakeHost() {
  const calls: { method: string; request: Record<string, unknown> }[] = [];
  const held: Held[] = [];
  const holding = new Set<string>();
  const kept = {
    global: { scene: "none", matchSceneTheme: true, motion: "auto", customOpacity: false, timelineOpacity: 84, promptOpacity: 88 },
    globalRevision: 1, space: null as ScopedAppearanceDto | null, spaceRevision: 1, sessionPreview: null as string | null,
    scenes: [] as SceneItemDto[], disabled: false, byFlag: false, resolveStatus: "ok", refuse: null as string | null,
  };
  const channels: { push: (event: SceneWatchEvent) => void; end: () => void }[] = [];
  function answer<T>(method: string, request: unknown, make: () => T): Promise<T> {
    calls.push({ method, request: request as Record<string, unknown> });
    const value = make();
    if (!holding.has(method)) return Promise.resolve(value);
    return new Promise<T>(resolve => held.push({ method, request: request as Record<string, unknown>, release: () => resolve(value) }));
  }
  const status = (value: string): SceneStatusResponse => ({ status: value, message: null });
  const api = {
    resolve: request => answer<SceneResolveResponse>("resolve", request, () => ({ status: kept.resolveStatus, message: null, global: { ...kept.global }, globalRevision: `g${kept.globalRevision}`,
      space: kept.space, spaceRevision: `s${kept.spaceRevision}`, projectUser: null, projectUserRevision: null, projectInherited: null, projectRepo: null, projectRepoApproved: false,
      projectRepoDigest: null, projectRepoRevision: null, sessionPreview: request.sessionId ? kept.sessionPreview : null, scenesDisabled: kept.disabled, scenesDisabledByFlag: kept.byFlag })),
    list: request => answer<ScenesListResponse>("list", request, () => ({ status: "ok", scenes: [...kept.scenes], problems: [], globalDirectory: null, scenesDisabled: kept.disabled, scenesDisabledByFlag: kept.byFlag })),
    setSelection: (request: SceneSelectionRequest) => answer("setSelection", request, () => {
      if (kept.refuse) return status(kept.refuse);
      if (request.target === "global") {
        if (request.expectedRevision && request.expectedRevision !== `g${kept.globalRevision}`) return status("conflict");
        kept.global = { ...kept.global, scene: request.scene ?? kept.global.scene, timelineOpacity: request.timelineOpacity ?? kept.global.timelineOpacity,
          promptOpacity: request.promptOpacity ?? kept.global.promptOpacity, customOpacity: request.customOpacity ?? kept.global.customOpacity };
        kept.globalRevision++;
      } else if (request.target === "space") {
        if (request.expectedRevision && request.expectedRevision !== `s${kept.spaceRevision}`) return status("conflict");
        kept.space = request.appearance; kept.spaceRevision++;
      } else if (request.target === "session") kept.sessionPreview = request.scene || null;
      return status("ok");
    }),
    setDisabled: request => answer("setDisabled", request, () => { if (kept.byFlag) return status("disabled_by_flag"); kept.disabled = request.disabled; return status("ok"); }),
    reportEffective: (request: SceneEffectiveReportRequest) => answer("reportEffective", request, () => status("ok")),
    watch: async (request, options) => {
      calls.push({ method: "watch", request: request as unknown as Record<string, unknown> });
      const queue: SceneWatchEvent[] = [{ kind: "ready", revision: 0, sceneRef: null, sessionId: null }];
      let wake: (() => void) | null = null, ended = false;
      const channel = { push: (event: SceneWatchEvent) => { queue.push(event); wake?.(); }, end: () => { ended = true; wake?.(); } };
      channels.push(channel);
      options?.signal?.addEventListener("abort", channel.end, { once: true });
      return (async function* () {
        for (;;) {
          while (queue.length > 0) yield queue.shift()!;
          if (ended) return;
          await new Promise<void>(resolve => { wake = resolve; });
          wake = null;
        }
      })();
    },
  } as Partial<ScenesApi> as ScenesApi;
  return {
    api, calls, held, kept,
    hold: (...methods: string[]) => { for (const method of methods) holding.add(method); },
    /** Answers what is held, the oldest first, and holds nothing of these methods any more. */
    async release(...methods: string[]) {
      for (const method of methods) holding.delete(method);
      for (const answer of held.splice(0)) {
        if (methods.length === 0 || methods.includes(answer.method)) answer.release(); else held.push(answer);
      }
      await settle();
    },
    /** Answers the oldest held call of a method, and keeps holding the next ones. */
    async releaseOne(method: string) { const index = held.findIndex(value => value.method === method); assert.ok(index >= 0, `no held ${method}`); held.splice(index, 1)[0].release(); await settle(); },
    emit: (kind: string, sessionId: string | null = null) => channels.at(-1)!.push({ kind, revision: 1, sceneRef: null, sessionId }),
    /** The channel of the watch ends, as when the host or the connection stops. */
    drop: () => channels.at(-1)!.end(),
    count: (method: string) => calls.filter(call => call.method === method).length,
    of: (method: string) => calls.filter(call => call.method === method).map(call => call.request),
  };
}

function start(hint: ScenesBootHint, options: { writesWarmCache?: boolean; storage?: ReturnType<typeof fakeStorage> } = {}) {
  const host = fakeHost(), clock = fakeTimers(), storage = options.storage ?? fakeStorage();
  const hub = createScenesHub(host.api, { timers: clock.timers, storage, writesWarmCache: options.writesWarmCache ?? true });
  return { host, clock, storage, hub, connect: () => hub.connect(epoch, hint) };
}

const context: SceneContext = { spaceId: "space-1", projectId: "project-1", sessionId: "session-1" };
const other: SceneContext = { spaceId: "space-1", projectId: "project-2", sessionId: "session-2" };
const baseline: SceneBaseline = { theme: "dark", darker: false, colorScheme: "blueprint" };
const shown = (hub: ReturnType<typeof createScenesHub>, of: SceneContext) => resolveEffectiveAppearance({ layers: hub.layersOf(of).layers, baseline, systemDark: true, reducedMotion: false,
  scenesDisabled: hub.getSnapshot().scenesDisabled, lookup: hub.lookup(of.spaceId, of.projectId) });

test("a host with no scene configured is only listened to: panes that mount, switch and report ask nothing", async () => {
  const { host, clock, hub, connect } = start({ scenesConfigured: false });
  const disconnect = connect();
  const first = hub.watchContext(context);
  const second = hub.watchContext(other);
  first();
  hub.watchContext({ spaceId: "space-2", projectId: null, sessionId: null });
  hub.reportEffective(context, shown(hub, context), baseline, true);
  hub.reportEffective(other, shown(hub, other), baseline, true, false);
  await clock.advance(sceneReportMilliseconds * 4);
  assert.deepEqual(host.calls.map(call => call.method), ["watch"], "one watch, and nothing else");
  assert.equal(hub.getSnapshot().active, false);
  assert.equal(shown(hub, context).scene, null);

  // A scene written to a folder changes nothing for a window that shows none.
  host.emit("catalog");
  await clock.advance(sceneCoalesceMilliseconds * 2);
  assert.deepEqual(host.calls.map(call => call.method), ["watch"]);
  second(); disconnect();
});

test("a selection made elsewhere wakes a hub that only listened: what the panes show is read then", async () => {
  const { host, clock, hub, connect } = start({ scenesConfigured: false });
  connect();
  hub.watchContext(context);
  const hidden = hub.watchContext(other);
  hidden();
  await clock.advance(100);
  assert.equal(host.count("resolve"), 0);

  host.kept.global.scene = "builtin:night-sky";
  host.emit("selection");
  await clock.advance(sceneCoalesceMilliseconds);
  assert.equal(hub.getSnapshot().active, true);
  assert.deepEqual(host.of("resolve").map(request => request.sessionId), ["session-1"], "only the context a pane shows is read");
  assert.equal(hub.layersOf(context).layers.global.scene, "builtin:night-sky");
});

test("the preview an agent gives a session wakes the hub too, and so does the user who opens the scenes", async () => {
  const agent = start({ scenesConfigured: false });
  agent.connect();
  agent.hub.watchContext(context);
  agent.host.kept.sessionPreview = "builtin:night-sky";
  agent.host.emit("session-preview", "session-1");
  await agent.clock.advance(sceneCoalesceMilliseconds);
  assert.equal(agent.hub.layersOf(context).layers.sessionPreview, "builtin:night-sky");

  const user = start({ scenesConfigured: false });
  user.connect();
  user.hub.watchContext(context);
  await user.clock.advance(100);
  assert.equal(user.host.count("resolve"), 0);
  user.hub.wake();
  await user.clock.advance(0);
  assert.equal(user.host.count("resolve"), 1);
  assert.equal(user.hub.layersOf(context).loaded, true);
  // The next host of the window is read at once: the user still has the scenes open.
  user.hub.connect("host-2", { scenesConfigured: false });
  await user.clock.advance(0);
  assert.deepEqual(user.host.of("resolve").map(request => request.expectedEpoch), [epoch, "host-2"]);
});

test("scenes disabled at the start are not read, and the catalog is read only while something shows it", async () => {
  const disabled = start({ scenesConfigured: true, scenesDisabled: true });
  disabled.connect();
  disabled.hub.watchContext(context);
  await disabled.clock.advance(100);
  assert.deepEqual(disabled.host.calls.map(call => call.method), ["watch"]);
  assert.equal(disabled.hub.getSnapshot().scenesDisabled, true);

  const { host, clock, hub, connect } = start({ scenesConfigured: true });
  connect();
  const showing = hub.watchCatalog("space-1", "project-1");
  await clock.advance(0);
  assert.equal(host.count("list"), 1);
  assert.equal(hub.catalogReady("space-1", "project-1"), true);
  showing();
  host.kept.scenes = [sceneItem("builtin:night-sky")];
  host.emit("catalog");
  await clock.advance(sceneCoalesceMilliseconds * 2);
  assert.equal(host.count("list"), 1, "a catalog nothing shows is not read again");
  hub.watchCatalog("space-1", "project-1");
  await clock.advance(0);
  assert.equal(host.count("list"), 2, "and is read again once it is shown");
  assert.equal(hub.lookup("space-1", "project-1")("builtin:night-sky")?.name, "builtin:night-sky");
});

test("a change told while the layers are read is read again after that read, never answered with the read before it", async () => {
  const { host, clock, hub, connect } = start({ scenesConfigured: true });
  connect();
  host.hold("resolve");
  hub.watchContext(context);
  await clock.advance(0);
  assert.equal(host.held.length, 1);

  host.kept.global.scene = "builtin:night-sky";
  host.emit("selection");
  await clock.advance(sceneCoalesceMilliseconds);
  assert.equal(host.count("resolve"), 1, "one read at a time");

  // The first answer is of before the change; the hub asks again by itself.
  await host.release("resolve");
  await clock.advance(0);
  assert.equal(host.count("resolve"), 2);
  assert.equal(hub.layersOf(context).layers.global.scene, "builtin:night-sky");
});

test("layers no pane shows are read again when a pane shows them again", async () => {
  const { host, clock, hub, connect } = start({ scenesConfigured: true });
  connect();
  const pane = hub.watchContext(context);
  await clock.advance(0);
  pane();
  host.kept.global.scene = "builtin:night-sky";
  host.emit("selection");
  await clock.advance(sceneCoalesceMilliseconds * 2);
  assert.equal(host.count("resolve"), 1, "nothing shows the context");
  hub.watchContext(context);
  await clock.advance(0);
  assert.equal(host.count("resolve"), 2);
  assert.equal(hub.layersOf(context).layers.global.scene, "builtin:night-sky");
});

test("when the host listens again after a drop, what is shown is read again, the answer of before is dropped and the host is told again what the window shows", async () => {
  const { host, clock, hub, connect } = start({ scenesConfigured: true });
  connect();
  hub.watchContext(context);
  await clock.advance(0);
  hub.reportEffective(context, shown(hub, context), baseline, true);
  await clock.advance(sceneReportMilliseconds);
  assert.equal(host.count("reportEffective"), 1);

  // A read is in flight when the channel ends; the selection changes while nothing is told.
  host.hold("resolve");
  host.emit("selection");
  await clock.advance(sceneCoalesceMilliseconds);
  assert.equal(host.held.length, 1);
  host.drop();
  host.kept.global.scene = "builtin:night-sky";
  await clock.advance(sceneReconnectMilliseconds);
  assert.equal(host.count("watch"), 2);
  assert.equal(host.held.length, 2, "the host said it is ready: the context is read again");

  await host.releaseOne("resolve");
  assert.equal(hub.layersOf(context).layers.global.scene, "none", "the answer of before the drop is not shown");
  await host.release("resolve");
  assert.equal(hub.layersOf(context).layers.global.scene, "builtin:night-sky");

  await clock.advance(sceneReportMilliseconds);
  assert.equal(host.count("reportEffective"), 2, "the host forgot what the window showed when the channel ended");
});

test("the answer of a host that is not the one of the window any more is dropped", async () => {
  const { host, clock, hub, connect } = start({ scenesConfigured: true });
  connect();
  host.kept.resolveStatus = "stale_epoch";
  hub.watchContext(context);
  await clock.advance(0);
  assert.equal(hub.layersOf(context).loaded, false);
  assert.equal(hub.layersOf(context).status, "");
});

test("the writes of a scope go one at a time: a slider that moves sends its last value, with the revision the host gave after the write before", async () => {
  const { host, clock, hub, connect } = start({ scenesConfigured: true });
  connect();
  hub.watchContext(context);
  hub.watchContext(other);
  await clock.advance(0);

  host.hold("setSelection");
  const first = hub.setSelection(context, { target: "global", timelineOpacity: 70 });
  const second = hub.setSelection(context, { target: "global", timelineOpacity: 60 });
  const third = hub.setSelection(context, { target: "global", timelineOpacity: 50, promptOpacity: 80 });
  await clock.advance(0);
  assert.equal(host.count("setSelection"), 1);
  assert.deepEqual([hub.layersOf(context).layers.global.timelineOpacity, hub.layersOf(context).layers.global.promptOpacity], [50, 80], "the controls show the last values at once");
  assert.deepEqual([hub.layersOf(other).layers.global.timelineOpacity], [50], "in every pane");

  await host.release("setSelection");
  await clock.advance(sceneCoalesceMilliseconds);
  assert.deepEqual((await Promise.all([first, second, third])).map(reply => reply.status), ["ok", "ok", "ok"]);
  assert.deepEqual(host.of("setSelection").map(request => [request.timelineOpacity, request.promptOpacity, request.expectedRevision]), [[70, null, "g1"], [50, 80, "g2"]],
    "the value in between is never sent, and no write refuses the one before it");
  assert.deepEqual([host.kept.global.timelineOpacity, host.kept.global.promptOpacity], [50, 80]);
  assert.deepEqual([hub.layersOf(context).layers.global.timelineOpacity, hub.layersOf(context).layers.revisions.global], [50, "g3"]);
});

test("a write the host refuses puts back what the host has, and the next write goes with its revision", async () => {
  const { host, clock, hub, connect } = start({ scenesConfigured: true });
  connect();
  hub.watchContext(context);
  await clock.advance(0);
  // Another window changed the global preferences, and this one has not read them yet.
  host.kept.global.timelineOpacity = 40; host.kept.globalRevision = 5;

  host.hold("setSelection");
  const refused = hub.setSelection(context, { target: "global", timelineOpacity: 70 });
  await clock.advance(0);
  assert.equal(hub.layersOf(context).layers.global.timelineOpacity, 70);
  await host.release("setSelection");
  assert.equal((await refused).status, "conflict");
  await clock.advance(sceneCoalesceMilliseconds);
  assert.equal(host.kept.global.timelineOpacity, 40, "nothing of the other window is overwritten");
  assert.deepEqual([hub.layersOf(context).layers.global.timelineOpacity, hub.layersOf(context).layers.revisions.global], [40, "g5"]);

  assert.equal((await hub.setSelection(context, { target: "global", timelineOpacity: 66 })).status, "ok");
  assert.equal(host.of("setSelection").at(-1)!.expectedRevision, "g5");
  assert.equal(host.kept.global.timelineOpacity, 66);
});

test("a write that fails puts the confirmed values back, for the appearance of a space too", async () => {
  const { host, clock, hub, connect } = start({ scenesConfigured: true });
  connect();
  hub.watchContext(context);
  await clock.advance(0);
  host.kept.refuse = "failed";
  host.hold("setSelection");
  const appearance: ScopedAppearanceDto = { scene: "builtin:night-sky", matchSceneTheme: null, theme: null, darker: null, colorScheme: null, timelineOpacity: null, promptOpacity: null };
  const write = hub.setSelection(context, { target: "space", spaceId: "space-1", appearance });
  await clock.advance(0);
  assert.equal(hub.layersOf(context).layers.space?.scene, "builtin:night-sky");
  assert.equal(host.of("setSelection")[0].expectedRevision, "s1");
  await host.release("setSelection");
  assert.equal((await write).status, "failed");
  assert.equal(hub.layersOf(context).layers.space, null);
});

test("disabling every scene asks the host for it alone and erases no selection; a window started without scenes cannot enable them", async () => {
  const { host, clock, hub, connect } = start({ scenesConfigured: true });
  connect();
  host.kept.global.scene = "builtin:night-sky";
  hub.watchContext(context);
  hub.preview.set(shown(hub, context));
  await clock.advance(0);

  assert.equal((await hub.setDisabled(true)).status, "ok");
  assert.deepEqual(host.of("setDisabled"), [{ expectedEpoch: epoch, disabled: true }]);
  assert.equal(host.count("setSelection"), 0);
  assert.equal(host.kept.global.scene, "builtin:night-sky");
  assert.deepEqual([hub.getSnapshot().scenesDisabled, hub.getSnapshot().scenesDisabledByFlag, hub.preview.get()], [true, false, null]);
  assert.equal(shown(hub, context).scene, null);

  assert.equal((await hub.setDisabled(false)).status, "ok");
  await clock.advance(sceneCoalesceMilliseconds);
  assert.equal(hub.getSnapshot().scenesDisabled, false);

  host.kept.byFlag = true;
  assert.equal((await hub.setDisabled(false)).status, "disabled_by_flag");
  assert.deepEqual([hub.getSnapshot().scenesDisabled, hub.getSnapshot().scenesDisabledByFlag], [true, true]);
});

test("a hub woken on a host started without scenes learns it from the first answer, and stops reading", async () => {
  const { host, clock, hub, connect } = start({ scenesConfigured: true, scenesDisabled: true });
  host.kept.disabled = true; host.kept.byFlag = true;
  connect();
  hub.watchContext(context);
  hub.wake();
  await clock.advance(0);
  assert.equal(host.count("resolve"), 1);
  assert.equal(hub.getSnapshot().scenesDisabledByFlag, true);
  host.emit("selection");
  await clock.advance(sceneCoalesceMilliseconds * 2);
  assert.equal(host.count("resolve"), 1);
});

test("a project reference without its owner, or with the project of the pane for a scene of the repository above, names the scene the host means", async () => {
  const { host, clock, hub, connect } = start({ scenesConfigured: true });
  connect();
  host.kept.scenes = [sceneItem("project:Project-1/forest"), sceneItem("project:root/hills", { inherited: true }), sceneItem("space:space-1/dawn")];
  hub.watchCatalog("space-1", "project-1");
  await clock.advance(0);
  const lookup = hub.lookup("space-1", "project-1");
  assert.equal(lookup("project:forest")?.ref, "project:Project-1/forest");
  assert.equal(lookup("project:project-1/forest")?.ref, "project:Project-1/forest", "owners compare without case, as on the host");
  assert.equal(lookup("project:hills")?.ref, "project:root/hills");
  assert.equal(lookup("project:project-1/hills")?.ref, "project:root/hills");
  assert.equal(lookup("project:other/forest"), null);
  assert.equal(lookup("space:space-1/dawn")?.ref, "space:space-1/dawn");
  assert.equal(lookup("space:dawn")?.ref, "space:space-1/dawn");

  // A selection that names it this way shows the scene, not a missing one.
  host.kept.space = { scene: "project:forest", matchSceneTheme: null, theme: null, darker: null, colorScheme: null, timelineOpacity: null, promptOpacity: null };
  hub.watchContext(context);
  await clock.advance(0);
  assert.deepEqual([shown(hub, context).scene?.ref, shown(hub, context).unresolvedRef], ["project:Project-1/forest", null]);
});

test("the host is told the scene that could not be shown, and that no session pane is in front", async () => {
  const { host, clock, hub, connect } = start({ scenesConfigured: true });
  connect();
  host.kept.global.scene = "global:gone";
  hub.watchContext(context);
  hub.watchCatalog("space-1", "project-1");
  await clock.advance(0);
  hub.reportEffective(context, shown(hub, context), baseline, true);
  await clock.advance(sceneReportMilliseconds);
  const told = host.of("reportEffective")[0];
  assert.deepEqual([told.sceneRef, told.unresolvedSceneRef, told.unresolvedReason, told.visible], ["none", "global:gone", "missing", true]);

  hub.reportEffective(context, shown(hub, context), baseline, true, false);
  await clock.advance(sceneReportMilliseconds);
  assert.equal(host.of("reportEffective").at(-1)!.visible, false);
  assert.equal(host.count("reportEffective"), 2);
});

test("only the main window keeps the global scene the host confirmed for the next start, without an address, a shader or an approval", async () => {
  const main = start({ scenesConfigured: true });
  main.host.kept.global.scene = "builtin:night-sky";
  main.host.kept.scenes = [sceneItem("builtin:night-sky")];
  main.connect();
  main.hub.watchContext(context);
  main.hub.watchCatalog("space-1", "project-1");
  await main.clock.advance(0);
  const stored = main.storage.values.get(sceneWarmCacheKey)!;
  assert.ok(stored, "the main window keeps it");
  assert.ok(!stored.includes("/_scenes/"), "no address of this run");
  const kept = JSON.parse(stored) as { global: GlobalScenePreferences; scene: Scene };
  assert.deepEqual([kept.global.scene, kept.scene.ref, kept.scene.fill], ["builtin:night-sky", "builtin:night-sky", "#102030"]);
  assert.ok(!["image", "shader", "trusted", "previewUrl"].some(field => field in kept.scene));

  // Neither a preview nor a change the host has not confirmed is kept.
  main.host.hold("setSelection");
  main.hub.preview.set(shown(main.hub, context));
  void main.hub.setSelection(context, { target: "global", scene: "builtin:other" });
  await main.clock.advance(0);
  assert.equal(main.storage.values.get(sceneWarmCacheKey), stored);

  const secondary = start({ scenesConfigured: true }, { writesWarmCache: false, storage: fakeStorage({ [sceneWarmCacheKey]: stored }) });
  secondary.host.kept.global.scene = "builtin:desert";
  secondary.host.kept.scenes = [sceneItem("builtin:desert")];
  secondary.host.hold("resolve", "list");
  secondary.connect();
  secondary.hub.watchContext(context);
  secondary.hub.watchCatalog("space-1", "project-1");
  await secondary.clock.advance(0);
  assert.equal(shown(secondary.hub, context).scene?.ref, "builtin:night-sky", "it shows what the main window kept before the host answers");
  await secondary.host.release("resolve", "list");
  await secondary.clock.advance(0);
  assert.equal(shown(secondary.hub, context).scene?.ref, "builtin:desert");
  assert.equal(secondary.storage.values.get(sceneWarmCacheKey), stored, "and writes nothing");
});

test("what was kept is read without addresses, shader or approval, whatever was stored, and forgotten on a host with no scene", () => {
  const tampered = JSON.stringify({ global: { scene: "global:mine", matchSceneTheme: true, motion: "on", customOpacity: false, timelineOpacity: 84, promptOpacity: 88 },
    scene: sceneItem("global:mine", { trusted: false, customShaderSha256: "a".repeat(64), shader: { preset: "custom", mode: "composite", shaderUrl: "/_scenes/old/shader.frag", maskUrl: null,
      blendMode: "normal", speed: 1, intensity: 1, opacity: 1, fps: 30, stillTime: 2, uniforms: null } }) });
  const cache = readSceneWarmCache(() => tampered)!;
  assert.deepEqual([cache.scene?.ref, cache.scene?.image, cache.scene?.shader, cache.scene?.previewUrl, cache.scene?.animated, cache.scene?.customShaderSha256], ["global:mine", null, null, null, false, null]);
  assert.equal(readSceneWarmCache(() => "{"), null);
  assert.equal(readSceneWarmCache(() => JSON.stringify({ global: { scene: "builtin:a" }, scene: sceneItem("builtin:b") }))?.scene, null, "a scene that is not the selected one is not shown");

  const { hub, storage, connect } = start({ scenesConfigured: false }, { storage: fakeStorage({ [sceneWarmCacheKey]: tampered }) });
  connect();
  assert.equal(storage.values.has(sceneWarmCacheKey), false);
  assert.deepEqual(hub.layersOf(context).layers, emptySceneLayers);
});
