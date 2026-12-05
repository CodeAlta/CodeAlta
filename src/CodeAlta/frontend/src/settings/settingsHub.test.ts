import assert from "node:assert/strict";
import test from "node:test";
import type { SettingsEvent } from "#neoastra";
import { createSettingsHub, type SettingsApi } from "./settingsHub";

type Given = Partial<SettingsEvent> & { kind: string };
type Stream = { signal?: AbortSignal; give(event: Given): void };

// A host whose events a test gives, one stream per watch; `told` records what the page says it showed, and the catalog
// answers when the test lets it.
function host(catalogReady = true) {
  const streams: Stream[] = [], told: (string | null)[] = [];
  let answerCatalog: () => void = () => { };
  const catalogGate = catalogReady ? Promise.resolve() : new Promise<void>(resolve => { answerCatalog = resolve; });
  const api = {
    catalog: async () => { await catalogGate; return { status: "ok", settings: [] }; },
    get: async () => ({ status: "unavailable", value: null, source: null, message: null, choices: null }),
    set: async () => ({ status: "unavailable", value: null, previous: null, message: null }),
    reportWindow: async () => ({ status: "ok" }),
    told: async (request: { change: string | null }) => { told.push(request.change); return { status: "ok" }; },
    watch: async (_request: unknown, options?: { signal?: AbortSignal }) => {
      const events: SettingsEvent[] = [];
      let wake: (() => void) | undefined;
      streams.push({ signal: options?.signal, give: event => { events.push(event as SettingsEvent); wake?.(); } });
      return (async function* () {
        for (;;) {
          while (events.length) yield events.shift()!;
          await new Promise<void>(resolve => { wake = resolve; });
        }
      })();
    },
  } as unknown as SettingsApi;
  // What the hub does "soon" runs when the test says so.
  const due: (() => void)[] = [];
  const timers = { set: (callback: () => void) => { due.push(callback); return callback; }, clear: () => { } };
  const soon = () => { for (const callback of due.splice(0)) callback(); };
  return { api, streams, told, timers, soon, answerCatalog: () => answerCatalog() };
}

const turn = () => new Promise<void>(resolve => setImmediate(resolve));
const change = (id: string, setting = "sessions.archive_policies"): Given => ({ kind: "changed", id: setting, value: "[]", previous: "[]", change: id });

test("a change given to a page that went away before it read it is shown by the page that watches next, once", async () => {
  const { api, streams, told, timers } = host();
  const hub = createSettingsHub(api, { timers });
  const shown: string[] = [];
  hub.onEvent(event => { if (event.kind !== "changed") return; shown.push(event.change ?? ""); return true; });

  // React StrictMode in development: the effect runs, is torn down, and runs again.
  const first = hub.connect("host");
  first();
  const second = hub.connect("host");
  await turn();
  assert.equal(streams.length, 2);
  assert.equal(streams[0].signal?.aborted, true);

  // The host gives what it keeps to each page that watches: the one that went away shows nothing and says nothing.
  streams[0].give(change("c1"));
  await turn();
  assert.deepEqual([shown, told], [[], []], "a page that went away neither shows a change nor says it did");
  streams[1].give(change("c1"));
  await turn();
  assert.deepEqual([shown, told], [["c1"], ["c1"]], "the page that watches shows it and tells the host");

  // The host gives it again before the answer arrived: it is not shown twice, and the host is told again.
  streams[1].give(change("c1"));
  streams[1].give(change("c2"));
  await turn();
  assert.deepEqual([shown, told], [["c1", "c2"], ["c1", "c1", "c2"]]);
  second();
});

test("the host is told of a change only once it was shown: one that cannot be shown yet waits", async () => {
  const { api, streams, told, timers, soon, answerCatalog } = host(false);
  const hub = createSettingsHub(api, { timers });
  const stop = hub.connect("host");
  await turn();

  // Nobody listens, and the host has not said which settings exist: the change waits, and the host keeps it.
  streams[0].give(change("c1"));
  await turn();
  assert.deepEqual(told, []);
  // The window listens, but knows a setting of a plugin only once its settings are read.
  const known = new Set(["sessions.archive_policies"]);
  const shown: string[] = [];
  hub.onEvent(event => {
    if (event.kind !== "changed") return;
    if (!known.has(event.id ?? "")) return false;
    shown.push(event.change ?? "");
    return true;
  });
  // A listener that shows nothing, such as the one that applies the settings the page keeps, tells nothing.
  hub.onEvent(() => { });
  soon();
  assert.deepEqual([shown, told], [[], []], "before the catalog is read, nothing is shown: a setting of a plugin would not be known");
  answerCatalog();
  await turn();
  soon();
  assert.deepEqual([shown, told], [["c1"], ["c1"]], "shown once the settings are known");

  streams[0].give(change("c2", "plugins.builds.branch"));
  await turn();
  assert.deepEqual([shown, told], [["c1"], ["c1"]], "a setting the window does not know is not said to be shown");
  // The plugin started: the host says the settings changed, the window reads them, and the change is shown.
  known.add("plugins.builds.branch");
  streams[0].give({ kind: "catalog" });
  await turn();
  soon();
  assert.deepEqual([shown, told], [["c1", "c2"], ["c1", "c2"]]);
  stop();
});

test("a change of a setting takes the place of an older one of the same setting that waits", async () => {
  const { api, streams, told, timers, soon, answerCatalog } = host(false);
  const hub = createSettingsHub(api, { timers });
  const shown: string[] = [];
  hub.onEvent(event => { if (event.kind !== "changed") return; shown.push(event.change ?? ""); return true; });
  const stop = hub.connect("host");
  await turn();

  // Three changes wait for the catalog: the host keeps one per setting, so the second of a setting replaced the first.
  streams[0].give(change("c1"));
  streams[0].give(change("c2"));
  streams[0].give(change("c3", "sessions.title"));
  streams[0].give({ ...change("c4"), projectId: "p1" });
  await turn();
  answerCatalog();
  await turn();
  soon();
  assert.deepEqual([shown, told], [["c2", "c3", "c4"], ["c2", "c3", "c4"]], "the older change is not shown after the one that replaced it");
  stop();
});

test("the other events are given as they come, to every listener", async () => {
  const { api, streams, told, timers } = host();
  const hub = createSettingsHub(api, { timers });
  const seen: string[] = [];
  hub.onEvent(event => { seen.push(`${event.kind}:${event.page ?? event.id ?? ""}`); });
  const stop = hub.connect("host");
  await turn();
  streams[0].give({ kind: "show", page: "storage" });
  streams[0].give({ kind: "show", page: "storage" });
  // A change without an id is given as it comes, and nothing is told of it.
  streams[0].give({ kind: "changed", id: "sessions.title" });
  await turn();
  assert.deepEqual(seen, ["show:storage", "show:storage", "changed:sessions.title"]);
  assert.deepEqual(told, []);
  stop();
});
