import assert from "node:assert/strict";
import test from "node:test";
import type { SettingsEvent } from "#neoastra";
import { createSettingsHub, type SettingsApi } from "./settingsHub";

type Stream = { signal?: AbortSignal; give(event: Partial<SettingsEvent> & { kind: string }): void };

// A host whose events a test gives, one stream per watch; `told` records what the page says it showed.
function host() {
  const streams: Stream[] = [], told: (string | null)[] = [];
  const api = {
    catalog: async () => ({ status: "ok", settings: [] }),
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
  return { api, streams, told };
}

const turn = () => new Promise<void>(resolve => setImmediate(resolve));
const change = (id: string): Partial<SettingsEvent> & { kind: string } => ({ kind: "changed", id: "sessions.archive_policies", value: "[]", previous: "[]", change: id });

test("a change given to a page that went away before it read it is shown by the page that watches next, once", async () => {
  const { api, streams, told } = host();
  const hub = createSettingsHub(api);
  const shown: string[] = [];
  hub.onEvent(event => { if (event.kind === "changed") shown.push(event.change ?? ""); });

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

test("a change nobody listens to is left to the host, and the other events are given as they come", async () => {
  const { api, streams, told } = host();
  const hub = createSettingsHub(api);
  const stop = hub.connect("host");
  await turn();
  streams[0].give(change("c1"));
  await turn();
  assert.deepEqual(told, [], "nothing showed it: the host keeps it");

  const seen: string[] = [];
  hub.onEvent(event => seen.push(`${event.kind}:${event.change ?? event.page ?? ""}`));
  streams[0].give(change("c1"));
  streams[0].give({ kind: "show", page: "storage" });
  streams[0].give({ kind: "show", page: "storage" });
  // A change of an older host has no id: it is given as it comes.
  streams[0].give({ kind: "changed", id: "sessions.title" });
  await turn();
  assert.deepEqual(seen, ["changed:c1", "show:storage", "show:storage", "changed:"]);
  assert.deepEqual(told, ["c1"]);
  stop();
});
