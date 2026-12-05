// The isolated bridge of the session window, with a Pseudonymizer plugin the test turns on and off: the host lists the
// settings of a plugin while it runs, and tells the window when that list changed.
import type { SettingsDescriptor, SettingsEvent } from "#neoastra";
import { settings as demoSettings } from "../demo-api";
export * from "../selectedSessionMenu.neoastra.mount";

const language: SettingsDescriptor = {
  id: "plugins.pseudonymizer.language", label: "Language of the documents", help: null, page: "plugin/builtin:pseudonymizer", section: null, kind: "text",
  choices: [], minimum: null, maximum: null, default: null, owner: "plugin", agents: "read", writable: true, managedBy: null, applies: "now", scopes: ["project"],
  keywords: [], plugin: "pseudonymizer", pluginName: "Pseudonymizer", available: true, project: null,
};
const state = { runs: false, changed: () => { } };
Object.assign(window, { pseudonymizerFixture: { turn(on: boolean) { state.runs = on; state.changed(); } } });

export const settings = {
  ...demoSettings,
  catalog: async () => ({ status: "ok", settings: state.runs ? [language] : [] }),
  watch: async (_request: unknown, options?: { signal?: AbortSignal }) => (async function* (): AsyncGenerator<SettingsEvent> {
    while (!options?.signal?.aborted) {
      await new Promise<void>(resolve => { state.changed = resolve; options?.signal?.addEventListener("abort", () => resolve(), { once: true }); });
      if (!options?.signal?.aborted) yield { kind: "catalog", id: null, expires: null, origin: null, page: null, previous: null, projectId: null, requestId: null, sessionId: null, value: null, who: null };
    }
  })(),
};
