import assert from "node:assert/strict";
import test from "node:test";
import type { SettingsCatalogResponse, SettingsDescriptor, SettingsEvent } from "#neoastra";
import { createSettingsHub, type SettingsApi } from "./settingsHub";

const epoch = "11111111-1111-4111-8111-111111111111";
const setting = (id: string): SettingsDescriptor => ({ id, label: id, help: null, page: "plugin/builtin:pseudonymizer", section: null, kind: "text", choices: [], minimum: null,
  maximum: null, default: null, owner: "plugin", agents: "read", writable: true, managedBy: null, applies: "now", scopes: ["user"], keywords: [], plugin: "pseudonymizer",
  pluginName: "Pseudonymizer", available: true, project: null });
const catalogEvent: SettingsEvent = { kind: "catalog", change: null, id: null, expires: null, origin: null, page: null, previous: null, projectId: null, requestId: null, sessionId: null, value: null, who: null };
const settled = async () => { for (let turn = 0; turn < 20; turn++) await Promise.resolve(); };

// A host whose list of settings the test changes, whose answers it can fail, and whose watches it opens and ends.
function host() {
  const state = { listed: [] as SettingsDescriptor[], failing: false, reads: 0, watches: [] as { send: (event: SettingsEvent) => void; end: () => void }[], opening: true,
    /** What the host waits for before it listens to the page. */
    gate: null as Promise<void> | null };
  const timers: { run: () => void; milliseconds: number }[] = [];
  const api: SettingsApi = {
    catalog: async (): Promise<SettingsCatalogResponse> => { state.reads++; if (state.failing) throw new Error("no answer"); return { status: "ok", settings: state.listed }; },
    get: async () => assert.fail("no value is read"), set: async () => assert.fail("no value is set"), reportWindow: async () => assert.fail("nothing is reported"), told: async () => assert.fail("nothing is told"),
    watch: async (_request, options) => {
      if (state.gate) await state.gate;
      if (!state.opening) throw new Error("the host is away");
      const waiting: SettingsEvent[] = [];
      let wake = () => { }, ended = false;
      state.watches.push({ send: event => { waiting.push(event); wake(); }, end: () => { ended = true; wake(); } });
      options?.signal?.addEventListener("abort", () => { ended = true; wake(); }, { once: true });
      return (async function* () {
        for (;;) {
          while (waiting.length > 0) yield waiting.shift()!;
          if (ended) return;
          await new Promise<void>(resolve => { wake = resolve; });
        }
      })();
    },
  };
  const hub = createSettingsHub(api, { reconnectMilliseconds: 50, timers: { set: (run, milliseconds) => { const timer = { run, milliseconds }; timers.push(timer); return timer; },
    clear: handle => { const index = timers.indexOf(handle as typeof timers[number]); if (index >= 0) timers.splice(index, 1); } } });
  const listed = () => hub.getSnapshot().descriptors?.map(descriptor => descriptor.id) ?? null;
  // Lets the time of the timers pass: each one that waits runs once.
  const later = async () => { for (const timer of timers.splice(0)) timer.run(); await settled(); };
  return { state, hub, listed, later, timers };
}

test("the catalog is read again once the host is listened to, so a change made before that is not missed", async () => {
  const { state, hub, listed } = host();
  let listen!: () => void;
  state.gate = new Promise<void>(resolve => { listen = resolve; });
  const disconnect = hub.connect(epoch);
  await settled();
  assert.deepEqual(listed(), [], "the settings show before the host is listened to");
  assert.equal(state.reads, 1);
  // The plugin is turned on after that read was answered and before the host is listened to: no event tells it.
  state.listed = [setting("plugins.pseudonymizer.language")];
  listen();
  await settled();
  assert.equal(state.watches.length, 1);
  assert.deepEqual(listed(), ["plugins.pseudonymizer.language"]);
  // From then on a change is told, and read.
  state.listed = [];
  state.watches[0].send(catalogEvent);
  await settled();
  assert.deepEqual(listed(), []);
  disconnect();
  assert.equal(listed(), null);
});

test("a change made while the host was not listened to is read when it is listened to again", async () => {
  const { state, hub, listed, later } = host();
  const disconnect = hub.connect(epoch);
  await settled();
  assert.deepEqual(listed(), []);
  // The watch ends (the host was busy, the connection broke); the plugin is turned on before the page listens again.
  state.opening = false;
  state.watches[0].end();
  await settled();
  state.listed = [setting("plugins.pseudonymizer.language")];
  await later();
  assert.deepEqual(listed(), [], "the host is still away: nothing was read");
  state.opening = true;
  await later();
  assert.equal(state.watches.length, 2);
  assert.deepEqual(listed(), ["plugins.pseudonymizer.language"], "no event told the change: the read that follows the new watch finds it");
  disconnect();
});

test("a read that got no answer is made again, and no more once the page left the host", async () => {
  const { state, hub, listed, later, timers } = host();
  state.failing = true;
  state.listed = [setting("plugins.pseudonymizer.language")];
  const disconnect = hub.connect(epoch);
  await settled();
  assert.equal(listed(), null, "nothing is known of the host yet");
  const asked = state.reads;
  await later();
  assert.ok(state.reads > asked, "asked again");
  state.failing = false;
  await later();
  assert.deepEqual(listed(), ["plugins.pseudonymizer.language"]);
  // An answer ends the asking.
  const answered = state.reads;
  await later();
  assert.equal(state.reads, answered);
  // A page that left asks nothing more, whatever was waiting.
  state.failing = true;
  state.watches.at(-1)!.send(catalogEvent);
  await settled();
  disconnect();
  assert.deepEqual(timers, []);
  const left = state.reads;
  await later();
  assert.equal(state.reads, left);
});
