// Disposable page: Settings > Models with its three tabs, over two enabled providers and a disabled one, tiers and
// Adaptive that use some of their models, and a refresh the test holds, fails or lets through. A test can also give it
// providers that list nothing, a long list, a selected session, tiers that are not read yet, and saves of Adaptive
// whose answers wait. Driven by
// modelCatalog.browser.test.ts through `catalogFixture`.
import { StrictMode, useState } from "react";
import { HotkeysProvider } from "@blueprintjs/core";
import { createRoot } from "react-dom/client";
import type { GlobalConfigModelTiersResponse, GlobalConfigSaveAdaptiveRequest, ModelCatalogModel, ModelCatalogModelsRequest, ModelCatalogProbeRequest, SessionChoicesRequest } from "#neoastra";
import { ModelCatalogPanel, type ModelsTabFocus } from "./ModelCatalogPanel";
import type { ModelsTab } from "./modelCatalog/modelsTabs";
import { composerTierEntries, createTierStore, readTierState } from "./modelTiers";
import { ComposerModelPicker } from "./ComposerModelPicker";
import { createNextSendSelectionStore, type CatalogNextSendTarget } from "./nextSendSelection";

const state = { reads: [] as string[], probes: [] as string[], listed: "retired", hold: false, pending: [] as (() => void)[],
  status: "ok", replyEpoch: "epoch", replyProvider: null as string | null, reject: false, saved: [] as string[],
  // The provider whose models cannot be listed; how many more providers there are, none of which lists its models; how
  // many more models the second provider lists; what was chosen for the next Send; the reads of the tiers that wait.
  unlisted: null as string | null, broken: 0, extra: 0, applied: [] as CatalogNextSendTarget[], tierReads: [] as ((answered?: boolean) => void)[],
  // Whether the answers of the saves of Adaptive wait, those that do, and what each save asked.
  holdAdaptive: false, pendingAdaptive: [] as (() => void)[], adaptiveAsked: [] as GlobalConfigSaveAdaptiveRequest["adaptive"][] };
const selections = createNextSendSelectionStore(() => null, () => {});
const readProviders = async () => ({ status: "ok", epoch: "epoch", truncated: false,
  providers: ["first", "second", "disabled", ...Array.from({ length: state.broken }, (_, index) => `broken-${index + 1}`)].map(id => ({ id, name: id, type: "openai-chat", enabled: id !== "disabled", availability: "Ready", isDefault: false, defaultModel: null, observedAt: null })) });
const model = (id: string, more: Partial<ModelCatalogModel> = {}): ModelCatalogModel => ({ id, name: id, description: null, efforts: [], defaultEffort: null,
  contextTokens: null, inputTokens: null, outputTokens: null, reasoning: null, tools: null, structuredOutput: null, imageInput: null, ...more });
const price = (input: number, output: number) => ({ input, output, cacheRead: null, cacheWrite: null, source: "fixture" });
// Each provider lists the model the test retires and replaces, then models that differ in what the list filters and sorts by.
const listed = (provider: string): ModelCatalogModel[] => provider === "first" ? [
  model(`first-${state.listed}`, { contextTokens: 400_000, outputTokens: 64_000, reasoning: true, tools: true, imageInput: true, price: price(5, 25), releaseDate: "2026-05-22", knowledge: "2026-01" }),
  model("first-mini", { contextTokens: 128_000, outputTokens: 16_000, reasoning: true, tools: true, price: price(0.5, 2), releaseDate: "2026-10-01" }),
  model("first-old", { contextTokens: 32_000, deprecated: true }),
] : [
  model(`second-${state.listed}`, { contextTokens: 200_000, tools: true, structuredOutput: true, openWeights: true }),
  model("second-mini", { contextTokens: 1_000_000, reasoning: true, tools: true, imageInput: true, price: price(1, 4) }),
  ...Array.from({ length: state.extra }, (_, index) => model(`second-extra-${String(index + 1).padStart(4, "0")}`)),
];
const readModels = async (request: ModelCatalogModelsRequest) => {
  state.reads.push(request.providerId);
  if (request.providerId === state.unlisted || request.providerId.startsWith("broken-"))
    return { status: "unavailable", epoch: "epoch", providerId: request.providerId, availability: "Unavailable", truncated: false, models: [] };
  return { status: "ok", epoch: "epoch", providerId: request.providerId, availability: "Ready", truncated: false, models: listed(request.providerId) };
};
const refreshModels = async (request: ModelCatalogProbeRequest) => {
  state.probes.push(request.providerId);
  if (state.hold) await new Promise<void>(resolve => state.pending.push(resolve));
  if (state.reject) throw new Error("private diagnostic");
  return { status: state.status, epoch: state.replyEpoch, providerId: state.replyProvider ?? request.providerId, availability: "Ready", reason: null };
};
// The Complex tier has first-mini; the Medium level of Adaptive runs on second-mini, with first-mini as its critic.
const target = (providerKey: string, modelId: string) => ({ providerKey, modelId, reasoning: [] });
const tiers: GlobalConfigModelTiersResponse = { status: "ok", message: null, source: "global", spaceId: null, adaptiveSource: "global", pending: false,
  fallback: { enabled: true, onQuota: true, onUnavailable: true, resume: false, maxResumes: 5 },
  tiers: [{ tier: "complex", builtIn: true, label: null, description: null, targets: [target("first", "first-mini")], choice: null }, { tier: "standard", builtIn: true, label: null, description: null, targets: [], choice: null }, { tier: "quick", builtIn: true, label: null, description: null, targets: [], choice: null }],
  adaptive: { level: "medium", levels: [{ level: "medium", model: target("second", "second-mini"), critics: [target("first", "first-mini")], choice: null, criticNames: null }] },
  adaptiveReady: true, adaptiveProposal: null };
// What the host answers: these tiers, or none with what is wrong once the test says the settings file writes them wrong.
let answered = tiers;
const store = createTierStore(async () => answered);
store.set("epoch", readTierState(tiers)!);
const answerTiers = (problem: string | null) => {
  answered = problem === null ? tiers : { ...tiers, status: "invalid", message: problem, tiers: tiers.tiers.map(list => ({ ...list, targets: [] })), adaptive: null, adaptiveReady: false };
  store.set("epoch", readTierState(answered)!);
};
const tierApi = {
  saveModelTiers: async () => { state.saved.push("tiers"); return tiers; },
  // The answer of a save says Adaptive as the save asked it; a test holds the answers to let them through when it wants.
  saveAdaptive: async (request: GlobalConfigSaveAdaptiveRequest) => {
    state.saved.push("adaptive"); state.adaptiveAsked.push(request.adaptive);
    if (state.holdAdaptive) await new Promise<void>(resolve => state.pendingAdaptive.push(resolve));
    return { ...tiers, adaptive: request.adaptive, adaptiveReady: (request.adaptive?.levels.length ?? 0) > 0 };
  },
};
// The selected session runs on the first provider, which offers its two current models for the next Send: each with
// the effort it starts with.
const readChoices = async (request: SessionChoicesRequest) => ({ status: "ok", epoch: request.expectedEpoch, sessionId: request.sessionId,
  current: { providerKey: "first", agentPromptId: "default", modelId: `first-${state.listed}`, reasoningEffort: null },
  prompts: [{ id: "default", name: "Default" }],
  models: [{ id: `first-${state.listed}`, name: "First", efforts: ["Medium", "High"], imageInput: true, startEffort: "High" }, { id: "first-mini", name: "Mini", efforts: ["Low", "High"], imageInput: false, startEffort: "Low" }] });
function Fixture() {
  const [mounted, setMounted] = useState(true);
  const [generation, setGeneration] = useState(0);
  const [focus, setFocus] = useState<ModelsTabFocus | null>(null);
  const [session, setSession] = useState(false);
  const [picker, setPicker] = useState(false);
  const [chosenTier, setChosenTier] = useState<string>();
  const [tierStore, setTierStore] = useState(store);
  Object.assign(state, { unmount: () => setMounted(false), remount: () => setGeneration(value => value + 1),
    open: (tab: ModelsTab) => setFocus(current => ({ tab, ticket: (current?.ticket ?? 0) + 1 })),
    selectSession: () => setSession(true), showTierPicker: () => setPicker(true), answerTiers,
    // The page opens again over tiers the host has not answered yet; `tierReads` answers them, or fails them with `false`.
    holdTiers: () => {
      setTierStore(createTierStore(() => new Promise((resolve, reject) => state.tierReads.push((answered = true) => answered ? resolve(tiers) : reject(new Error("no answer"))))));
      setGeneration(value => value + 1);
    } });
  if (picker) {
    const choices = ["complex", "standard", "quick", "review", "local"].map(tier => ({
      tier, builtIn: tier !== "review" && tier !== "local", label: tier === "review" ? "Code review" : null,
      description: tier === "review" ? "Check for regressions." : null, targets: [target("first", "first-mini")],
      choice: { providerKey: "first", providerName: "First", modelId: "first-mini", modelName: "Mini", reasoning: null },
    }));
    return <ComposerModelPicker id="tier-picker" value="first-mini" models={[{ id: "first-mini", name: "Mini" }]} onChange={() => { }}
      tiers={composerTierEntries(readTierState({ ...tiers, tiers: choices }), key => key)} currentTier={chosenTier} onChooseTier={setChosenTier} />;
  }
  return <div className="settings-dialog-content" style={{ height: "100%" }}>{mounted && <ModelCatalogPanel key={generation} epoch="epoch" readProviders={readProviders} readModels={readModels}
    refreshModels={refreshModels} readChoices={readChoices} target={session ? { epoch: "epoch", sessionId: "session-1" } : null} focus={focus} tierApi={tierApi} store={tierStore}
    selections={selections} pendingSend={false} pendingSelection={null} onApply={async chosen => { state.applied.push(chosen); return "applied"; }} />}</div>;
}
Object.assign(window, { catalogFixture: state });
createRoot(document.getElementById("root")!).render(<StrictMode><HotkeysProvider><Fixture /></HotkeysProvider></StrictMode>);
