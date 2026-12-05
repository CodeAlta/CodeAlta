// Disposable page: the editor of the model tiers, for the global tiers of Settings > Models and for the own tiers and
// fallback of a space, over a store and a save that answer at once, or a save the test holds. A third editor shows the
// tiers of the space the test chooses. Driven by modelTierSettings.browser.test.ts through `tiersFixture`.
import { StrictMode, useState } from "react";
import { createRoot } from "react-dom/client";
import type { GlobalConfigModelTiersResponse, GlobalConfigSaveModelTiersRequest, ModelCatalogModel, ModelCatalogProvider, ModelTierList } from "#neoastra";
import { createTierStore, readTierState } from "./modelTiers";
import { ModelTierSettings } from "./ModelTierSettings";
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
  ({ tier, targets: targets.map(([providerKey, modelId, reasoning]) => ({ providerKey, modelId, reasoning })), choice: null });

// What the host holds, by scope ("" for the global tiers), and what was saved.
const held = new Map<string, ModelTierList[]>([
  ["", [list("complex", [["claude-code", "opus", ["High", "XHigh"]], ["codex", "gpt-6.1", ["XHigh"]], ["gone", "m", []]]), list("standard", []), list("quick", [])]],
  ["business", [list("complex", []), list("standard", []), list("quick", [["claude-code", "haiku", ["Low"]], ["codex", "gpt-6.1", ["Medium", "High"]]])]],
]);
const fallbacks = new Map([["", { enabled: false, onQuota: true, onUnavailable: true, resume: false, maxResumes: 5 }], ["business", { enabled: false, onQuota: true, onUnavailable: true, resume: false, maxResumes: 5 }]]);
held.set("personal", [list("complex", []), list("standard", []), list("quick", [["claude-code", "sonnet", ["Low"]]])]);
fallbacks.set("personal", { enabled: false, onQuota: true, onUnavailable: true, resume: false, maxResumes: 5 });
const state = { saved: [] as GlobalConfigSaveModelTiersRequest[], holdSaves: false, pendingSaves: [] as (() => void)[] };
const reply = (spaceId: string | null): GlobalConfigModelTiersResponse =>
  ({ status: "ok", message: null, source: spaceId ? "space" : "global", spaceId, fallback: fallbacks.get(spaceId ?? "")!, tiers: held.get(spaceId ?? "")!, adaptive: null, adaptiveReady: false, adaptiveProposal: null, pending: false });
const store = createTierStore(async request => reply(request.spaceId));
const api = {
  saveModelTiers: async (request: GlobalConfigSaveModelTiersRequest) => {
    state.saved.push(request);
    if (state.holdSaves) await new Promise<void>(resolve => state.pendingSaves.push(resolve));
    held.set(request.spaceId ?? "", [...request.tiers]);
    fallbacks.set(request.spaceId ?? "", request.fallback);
    return reply(request.spaceId);
  },
};
store.set("epoch", readTierState(reply(null))!);
store.set("epoch", readTierState(reply("business"))!, { spaceId: "business" });
store.set("epoch", readTierState(reply("personal"))!, { spaceId: "personal" });
Object.assign(window, { tiersFixture: state });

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
    </div>
  </ShellLanguageContext.Provider>
</StrictMode>);
