// Disposable page: the editor of the model tiers, for the global tiers of Settings > Models and for the own tiers and
// fallback of a space, over a store and a host that answers at once, whose answers a test can hold or have refused. A
// third editor shows the tiers of the space the test chooses, and the last one is the choice of a space between the
// global tiers and its own. Driven by modelTierSettings.browser.test.ts through `tiersFixture`.
import { StrictMode, useState } from "react";
import { createRoot } from "react-dom/client";
import type { GlobalConfigModelTiersResponse, GlobalConfigSaveModelTiersRequest, ModelCatalogModel, ModelCatalogProvider, ModelTierList } from "#neoastra";
import { createTierStore, readTierState } from "./modelTiers";
import { ModelTierSettings } from "./ModelTierSettings";
import { SpaceModelTiers } from "./spaces/SpaceModelTiers";
import { readAssignments, type Space } from "./spaces/spaces";
import type { SpacesHub } from "./spaces/spacesHub";
import { ShellLanguageContext } from "./shellLanguage";

document.documentElement.classList.add("bp6-dark");

const provider = (id: string, name: string): ModelCatalogProvider =>
  ({ id, name, type: id, enabled: true, availability: "Ready", defaultModel: null, isDefault: false, observedAt: null });
const model = (id: string, name: string, efforts: string[]): ModelCatalogModel =>
  ({ id, name, efforts, defaultEffort: null, description: null, contextTokens: null, inputTokens: null, outputTokens: null, reasoning: true, tools: true, structuredOutput: null, imageInput: null });
const providers = [provider("claude-code", "Claude Code"), provider("codex", "Codex"), provider("work-claude", "Work Claude")];
const models = new Map([
  ["claude-code", [model("opus", "Opus", ["Medium", "High", "XHigh"]), model("sonnet", "Sonnet", ["Low", "Medium", "High"]), model("haiku", "Haiku", ["Low"])]],
  ["codex", [model("gpt-6.1", "GPT-6.1", ["Low", "Medium", "High", "XHigh"]), model("gpt-6.2", "GPT-6.2", ["Low", "Medium"])]],
  ["work-claude", [model("work-opus", "Work Opus", ["High"])]],
]);
// Codex is a provider of Personal alone, Work Claude of Business alone; Claude Code is in every space.
const spaces = {
  of: (key: string) => key === "codex" ? ["personal"] : key === "work-claude" ? ["business"] : [],
  name: (id: string) => id === "business" ? "Business" : "Personal",
};
const list = (tier: string, targets: [string, string, string[]][]): ModelTierList =>
  ({ tier, builtIn: ["complex", "standard", "quick"].includes(tier), label: null, description: null, targets: targets.map(([providerKey, modelId, reasoning]) => ({ providerKey, modelId, reasoning })), choice: null });

// What the host holds, by scope ("" for the global tiers), and what was saved.
const held = new Map<string, ModelTierList[]>([
  ["", [list("complex", [["claude-code", "opus", ["High", "XHigh"]], ["codex", "gpt-6.1", ["XHigh"]], ["gone", "m", []]]), list("standard", []), list("quick", [])]],
  ["business", [list("complex", []), list("standard", []), list("quick", [["claude-code", "haiku", ["Low"]], ["codex", "gpt-6.1", ["Medium", "High"]]])]],
]);
const fallbacks = new Map([["", { enabled: false, onQuota: true, onUnavailable: true, resume: false, maxResumes: 5 }], ["business", { enabled: false, onQuota: true, onUnavailable: true, resume: false, maxResumes: 5 }]]);
held.set("personal", [list("complex", []), list("standard", []), list("quick", [["claude-code", "sonnet", ["Low"]]])]);
fallbacks.set("personal", { enabled: false, onQuota: true, onUnavailable: true, resume: false, maxResumes: 5 });
held.set("client", [list("complex", []), list("standard", []), list("quick", [["claude-code", "opus", ["High"]]])]);
fallbacks.set("client", { enabled: false, onQuota: true, onUnavailable: true, resume: false, maxResumes: 5 });
// The spaces that gave up their own tiers for the global ones.
const following = new Set<string>();
const state = { saved: [] as GlobalConfigSaveModelTiersRequest[], holdSaves: false, failSaves: false, pendingSaves: [] as (() => void)[] };
const reply = (spaceId: string | null): GlobalConfigModelTiersResponse => {
  const own = spaceId && !following.has(spaceId) ? spaceId : "";
  return { status: "ok", message: null, source: own ? "space" : "global", spaceId, fallback: fallbacks.get(own)!, tiers: held.get(own)!, adaptiveSource: "global", adaptive: null, adaptiveReady: false, adaptiveProposal: null, pending: false };
};
const store = createTierStore(async request => reply(request.spaceId));
const api = {
  saveAdaptive: async () => { throw new Error("not used"); },
  // The host writes a save when it is asked, and its answer says what it holds then. A test holds the answers, to let
  // them through in the order it wants, or has the host refuse the save.
  saveModelTiers: async (request: GlobalConfigSaveModelTiersRequest) => {
    state.saved.push(request);
    let answer: GlobalConfigModelTiersResponse | null = null;
    if (!state.failSaves) {
      if (request.spaceId && request.useGlobal) following.add(request.spaceId);
      else {
        if (request.spaceId) following.delete(request.spaceId);
        held.set(request.spaceId ?? "", [...request.tiers]);
        fallbacks.set(request.spaceId ?? "", request.fallback);
      }
      answer = reply(request.spaceId);
    }
    if (state.holdSaves) await new Promise<void>(resolve => state.pendingSaves.push(resolve));
    if (!answer) throw new Error("no answer");
    return answer;
  },
};
// Another writer (another window, the agent) gives a space other tiers, and the window reads them.
const writeQuick = (space: string, model: string) => {
  held.set(space, [list("complex", []), list("standard", []), list("quick", [["claude-code", model, ["Low"]]])]);
  return store.refresh("epoch", { spaceId: space });
};
store.set("epoch", readTierState(reply(null))!);
store.set("epoch", readTierState(reply("business"))!, { spaceId: "business" });
store.set("epoch", readTierState(reply("personal"))!, { spaceId: "personal" });
store.set("epoch", readTierState(reply("client"))!, { spaceId: "client" });
Object.assign(window, { tiersFixture: Object.assign(state, { writeQuick }) });

// The page of a space, for its choice between the global tiers and its own.
const client: Space = { id: "client", name: "Client", description: null, icon: null, color: null, isDefault: false, projectIds: [], file: null, agentPrompt: null, disabledTools: [], ownTiers: true, ownAdaptive: false, identityEmail: null, identityParts: [], ownAppearance: false, sceneCount: 0 };
const snapshot = { spaces: [client], assignments: readAssignments({ status: "ok", providers: [], mcpServers: [], plugins: [], skills: [], prompts: [] }) };
const hub = { hostEpoch: () => "epoch", subscribe: () => () => {}, getSnapshot: () => snapshot } as unknown as SpacesHub;

// One editor for the tiers of the space shown, as the page of a space keeps it when another space is opened.
function SpaceTiers() {
  const [space, setSpace] = useState("business");
  Object.assign(state, { showSpace: setSpace });
  return <div id="shown" data-space={space}><ModelTierSettings epoch="epoch" spaceId={space} spaces={spaces} providers={providers} models={models} api={api} store={store} /></div>;
}

createRoot(document.getElementById("root")!).render(<StrictMode>
  <ShellLanguageContext.Provider value={{ locale: "en", choice: "en", setLanguage: () => {} }}>
    <div className="ide-shell" style={{ padding: 12, overflow: "auto", height: "100%", boxSizing: "border-box" }}>
      <div id="global"><ModelTierSettings epoch="epoch" spaces={spaces} providers={providers} models={models} api={api} store={store} /></div>
      <div id="space"><ModelTierSettings epoch="epoch" spaceId="business" spaces={spaces} providers={providers} models={models} api={api} store={store} /></div>
      <SpaceTiers />
      <div id="choice"><SpaceModelTiers space={client} spaces={[client]} hub={hub} canEdit busy={false} run={() => { throw new Error("the choice of the tiers saves by itself"); }} api={api} store={store} /></div>
    </div>
  </ShellLanguageContext.Provider>
</StrictMode>);
