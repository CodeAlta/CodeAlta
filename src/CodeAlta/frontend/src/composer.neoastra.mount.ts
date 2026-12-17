// Only explicit test-owned choices and receipt reads are reachable in this browser fixture;
// every other service is the inert one of the browser demo.
export * from "./demo-api";
import { modelCatalog as demoCatalog } from "./demo-api";
/**
 * What a test of a model its provider no longer lists sets on the window: the session runs `gone-model`, which the provider
 * lists only while `listed` is true; `reads` counts the reads of the models asked again, which wait for `gate` when set.
 */
type GoneFixture = { listed: boolean; reads: number; gate: Promise<void> | null };
const goneModel = () => (window as Window & { fixtureGone?: GoneFixture }).fixtureGone;
// As the host answers for a provider it does not know, such as one removed from the configuration.
export const modelCatalog = { ...demoCatalog,
  models: async ({ expectedEpoch }: { expectedEpoch: string }) => ({ status: "not_found", epoch: expectedEpoch, providerId: null, availability: "Unknown", models: [], truncated: false }),
  revalidate: async ({ expectedEpoch, providerId }: { expectedEpoch: string; providerId: string }) => {
    const fixture = goneModel();
    if (!fixture) return { status: "not_found", epoch: expectedEpoch, providerId: null, availability: "Unknown", current: false };
    fixture.reads++;
    if (fixture.gate) await fixture.gate;
    return { status: "ok", epoch: expectedEpoch, providerId, availability: "Ready", current: true };
  } };
/**
 * What a test of the permission mode sets on the window before the page loads: the provider then offers modes, and
 * the session holds `effort` (one its model may not list) and `mode` (null for the one of its provider). The host
 * answers a change of mode with `status`, and `calls` are the modes it was asked for.
 */
type PermissionFixture = { effort: string; mode: string | null; status: string; calls: string[] };
const permission = () => (window as Window & { fixturePermission?: PermissionFixture }).fixturePermission;
/**
 * What a test of a removed provider sets on the window: the provider of the session is no longer configured and
 * `replacement` is the default provider; `switched` names the provider the host was asked to switch to.
 */
type RemovedFixture = { replacement: string; switched: string[] };
const removed = () => (window as Window & { fixtureRemoved?: RemovedFixture }).fixtureRemoved;
/**
 * What a test of the options of a model sets on the window: the model of the session has a context and a fast mode,
 * with these values; `calls` are the `model:option=value` the host was asked for.
 */
type OptionsFixture = { context: string; fast: string; calls: string[] };
const modelOptions = () => (window as Window & { fixtureModelOptions?: OptionsFixture }).fixtureModelOptions;
const optionsOf = (fixture: OptionsFixture) => [
  { id: "context", name: "Context", value: fixture.context, values: [{ value: "300k", name: "300K" }, { value: "1m", name: "1M" }] },
  { id: "fast", name: "Fast", value: fixture.fast, values: [{ value: "false", name: "Off" }, { value: "true", name: "On" }], toggle: true }];
/**
 * What a test of the options of a session sets on the window: the options the host keeps for it, its model having a fast
 * mode off by default; `calls` are the options the host was asked for.
 */
type SessionOptionsFixture = { options: { subSessions: boolean; fastMode?: boolean | null }; calls: unknown[] };
const sessionOptions = () => (window as Window & { fixtureSessionOptions?: SessionOptionsFixture }).fixtureSessionOptions;
// The provider of the session: the removed one until the host switched it.
const provider = () => removed()?.switched.at(-1) ?? (removed() ? "fixture-removed" : "fixture-provider");
export const sessionOperations = { stopSubAgents: async () => ({ status: "unavailable" }), reviewBeforeCommit: async () => ({ status: "unavailable" }),
  searchReferences: async ({ expectedEpoch }: { expectedEpoch: string }) => ({ status: "ok", epoch: expectedEpoch, items: [], total: 0 }), setReviewBeforeCommit: async () => ({ status: "unavailable" }),
  options: async ({ expectedEpoch, sessionId }: { expectedEpoch: string; sessionId: string }) => sessionOptions()
    ? { status: "ok", epoch: expectedEpoch, sessionId, options: sessionOptions()!.options } : { status: "unavailable" },
  setOptions: async ({ expectedEpoch, sessionId, options }: { expectedEpoch: string; sessionId: string; options: SessionOptionsFixture["options"] }) => {
    const fixture = sessionOptions();
    if (!fixture) return { status: "unavailable" };
    fixture.calls.push(options);
    fixture.options = options;
    // As on the host, a speed reported before a new choice says nothing of its next turn.
    (window as Window & { fixtureReportedFastMode?: boolean | null }).fixtureReportedFastMode = null;
    return { status: "ok", epoch: expectedEpoch, sessionId, options };
  },
  providerChoices: async ({ expectedEpoch, sessionId }: { expectedEpoch: string; sessionId: string }) => ({ status: "ok", epoch: expectedEpoch, sessionId,
    runtimeInstanceId: "11111111-1111-4111-8111-111111111111", attachmentGeneration: null, providerKey: provider(), revision: "1",
    providers: [{ id: "fixture-provider", name: "Fixture Default" }] }),
  selectProvider: async ({ expectedEpoch, sessionId, providerKey, expectedProviderKey }: { expectedEpoch: string; sessionId: string; providerKey: string; expectedProviderKey: string }) => {
    if (expectedProviderKey !== provider()) return { status: "stale_selection", epoch: expectedEpoch, sessionId };
    removed()?.switched.push(providerKey);
    return { status: "ok", epoch: expectedEpoch, sessionId };
  },
  choices: async ({ expectedEpoch, sessionId }: { expectedEpoch: string; sessionId: string }) => {
  const fixture = window as Window & { fixtureChoiceReads?: number };
  fixture.fixtureChoiceReads = (fixture.fixtureChoiceReads ?? 0) + 1;
  const modes = permission();
  const gone = provider() === "fixture-removed";
  return {
  ...((window as Window & { fixtureChoicesFail?: boolean }).fixtureChoicesFail
    ? { status: "read_failed", current: null, prompts: [], models: [] }
    : gone ? { status: "ok", current: { providerKey: "fixture-removed", agentPromptId: "default", modelId: "removed-model", reasoningEffort: "medium" },
      prompts: [{ id: "default", name: "Default agent" }], models: [], providerUnavailable: true, replacementProvider: removed()!.replacement }
    : { status: "ok", current: { providerKey: "fixture-provider", agentPromptId: "default", modelId: goneModel() ? "gone-model" : "fixture-model", reasoningEffort: modes?.effort ?? "medium",
        ...(modes ? { permissionMode: modes.mode } : {}) },
      prompts: [{ id: "default", name: "Default agent" }, ...(modes ? [{ id: "plan", name: "Plan agent" }] : [])],
      // A model whose provider says it has no reasoning effort (Haiku of Claude Code), when the test asks for one.
      models: [(window as Window & { fixtureNoReasoning?: boolean }).fixtureNoReasoning
        ? { id: "fixture-model", name: "Fixture model", efforts: [], effortsComplete: true, imageInput: null, startEffort: null }
        : { id: "fixture-model", name: "Fixture model", efforts: ["low", "medium", "high"], imageInput: true, startEffort: "high",
          ...(modelOptions() ? { options: optionsOf(modelOptions()!) } : {}), ...(sessionOptions() ? { fastMode: false } : {}) },
        ...(goneModel()?.listed ? [{ id: "gone-model", name: "Gone model", efforts: ["medium"], imageInput: null, startEffort: "medium" }] : [])],
      ...(modes ? { permissionModes: [{ id: "default" }, { id: "acceptEdits" }, { id: "bypassPermissions" }], defaultPermissionMode: "bypassPermissions" } : {}),
      // The provider of the session was taken out of its space.
      ...((window as Window & { fixtureOutsideSpace?: boolean }).fixtureOutsideSpace ? { providerOutsideSpace: true, providerName: "Fixture Business" } : {}) }),
  epoch: expectedEpoch, sessionId,
}; }, setModelOption: async ({ expectedEpoch, sessionId, modelId, optionId, value }: { expectedEpoch: string; sessionId: string; modelId: string; optionId: string; value: string }) => {
  // The host keeps the option for the model and answers the choices as they are then.
  const fixture = modelOptions()!;
  fixture.calls.push(`${modelId}:${optionId}=${value}`);
  if (optionId === "context") fixture.context = value; else if (optionId === "fast") fixture.fast = value;
  return sessionOperations.choices({ expectedEpoch, sessionId });
}, setPermissionMode: async ({ expectedEpoch, sessionId, permissionMode }: { expectedEpoch: string; sessionId: string; permissionMode: string }) => {
  // The host takes the mode at once, or refuses it: "provider" gives the session back the mode of its provider.
  const modes = permission()!;
  modes.calls.push(permissionMode);
  if (modes.status === "ok") modes.mode = permissionMode === "provider" ? null : permissionMode;
  return { status: modes.status, epoch: expectedEpoch, sessionId, permissionMode: modes.status === "ok" ? modes.mode : null };
}, receipts: async ({ expectedEpoch }: { expectedEpoch: string }) => {
  const fixture = window as Window & { fixtureReceiptRows?: unknown[]; fixtureReceiptReads?: number };
  fixture.fixtureReceiptReads = (fixture.fixtureReceiptReads ?? 0) + 1;
  return { status: "ok", epoch: expectedEpoch, rows: fixture.fixtureReceiptRows ?? [], next: null };
} };
