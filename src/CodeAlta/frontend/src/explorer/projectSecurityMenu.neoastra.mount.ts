// The isolated bridge of the session window, with a Pseudonymizer plugin the test turns on and off: the host lists the
// settings of a plugin while it runs, keeps them while it does, and tells the window when that list changed. A project
// is made secure and normal again as the host does it, and what the window asked of the plugins is recorded.
import type { PseudonymizerModelsResponse, SettingsDescriptor, SettingsEvent, WorkspaceSnapshot } from "#neoastra";
import { plugins as demoPlugins, pseudonymizer as demoPseudonymizer, settings as demoSettings } from "../demo-api";
import { workspace as baseWorkspace } from "../selectedSessionMenu.neoastra.mount";
export * from "../selectedSessionMenu.neoastra.mount";

const language: SettingsDescriptor = {
  id: "plugins.pseudonymizer.language", label: "Language of the documents", help: null, page: "plugin/builtin:pseudonymizer", section: null, kind: "text",
  choices: [], minimum: null, maximum: null, default: null, owner: "plugin", agents: "read", writable: true, managedBy: null, applies: "now", scopes: ["project"],
  keywords: [], plugin: "pseudonymizer", pluginName: "Pseudonymizer", available: true, project: null,
};
const state = { runs: false, changed: () => { }, /** How many times the window read the list of the settings. */ reads: 0, values: new Map<string, string | null>(), secure: new Set<string>(), pluginSwitches: [] as unknown[],
  /** The repository of the projects is pseudonymized itself. */
  repository: false };
Object.assign(window, { pseudonymizerFixture: { state, turn(on: boolean) { state.runs = on; state.changed(); } } });
const models = (): PseudonymizerModelsResponse => ({ status: state.runs ? "ok" : "unavailable", download: null,
  languages: state.runs ? [{ id: "english", model: "ner-english", sizeMegabytes: 420, installed: true }, { id: "identifiers", model: null, sizeMegabytes: 0, installed: true }] : [] });

export const settings = {
  ...demoSettings,
  catalog: async () => { state.reads++; return { status: "ok", settings: state.runs ? [language] : [] }; },
  get: async (request: { id: string | null; projectId: string | null }) => ({ status: state.runs ? "ok" : "unavailable",
    value: state.values.get(`${request.projectId}/${request.id}`) ?? null, source: null, message: null, choices: null }),
  set: async (request: { id: string | null; projectId: string | null; value: string | null }) => {
    if (!state.runs) return { status: "unavailable", value: null, previous: null, message: null };
    state.values.set(`${request.projectId}/${request.id}`, request.value);
    return { status: "ok", value: request.value, previous: null, message: null };
  },
  watch: async (_request: unknown, options?: { signal?: AbortSignal }) => (async function* (): AsyncGenerator<SettingsEvent> {
    while (!options?.signal?.aborted) {
      await new Promise<void>(resolve => { state.changed = resolve; options?.signal?.addEventListener("abort", () => resolve(), { once: true }); });
      if (!options?.signal?.aborted) yield { kind: "catalog", change: null, id: null, expires: null, origin: null, page: null, previous: null, projectId: null, requestId: null, sessionId: null, value: null, who: null };
    }
  })(),
};
export const pseudonymizer = { ...demoPseudonymizer, models: async () => models(), install: async () => models() };
export const plugins = { ...demoPlugins, setEnabled: async (request: unknown) => { state.pluginSwitches.push(request); return { status: "ok", message: null, applied: true }; } };
export const workspace = {
  ...baseWorkspace,
  setProjectSecure: async (request: { projectId: string; secure: boolean }) => {
    // A project whose repository is pseudonymized stays secure once its own choice is gone, as the host answers.
    if (request.secure || state.repository) state.secure.add(request.projectId); else state.secure.delete(request.projectId);
    return { status: "ok", secure: request.secure || state.repository };
  },
  snapshot: async (): Promise<WorkspaceSnapshot> => {
    const snapshot = await baseWorkspace.snapshot();
    return { ...snapshot, projects: snapshot.projects.map(project => state.secure.has(project.id) ? { ...project, secure: true } : project) };
  },
};
