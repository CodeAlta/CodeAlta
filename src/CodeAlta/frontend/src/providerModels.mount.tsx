import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import type { GlobalConfigProvider, ModelCatalogModelsRequest, ModelCatalogModelsResponse } from "#neoastra";
import { ProviderSettings } from "./ProviderSettings";
import { useProviderFavoritesBridge } from "./providerListOrder";

const provider = (key: string): GlobalConfigProvider => ({ key, type: "openai-chat", enabled: true, displayName: key, effectiveName: key, model: null,
  reasoningEffort: null, apiUrl: "http://localhost/v1", effectiveApiUrl: "http://localhost/v1", apiKeyEnv: null, hasApiKey: false,
  defaults: { displayName: key, model: null, reasoningEffort: null, apiUrl: null, apiKeyEnv: null }, icon: null, color: null, anthropicApiKey: null, permissionMode: null, configDir: null, command: null, environment: null, modelsOrder: null });
const state = { calls: [] as ModelCatalogModelsRequest[], saved: [] as unknown[], favorites: [] as string[][], status: "ok", hold: false, pending: [] as (() => void)[],
  replyEpoch: "epoch", replyProvider: null as string | null, empty: false, truncated: false, listed: 0 };
// The first provider's template names a default model its live inventory no longer lists; "sized" exercises context-size switches.
const providers = [
  { ...provider("first"), defaults: { ...provider("first").defaults, model: "first-retired" } },
  provider("second"),
  { ...provider("sized"), model: "sized-opus", contextSize: 1_000_000 },
];
const sizedModels = [
  { id: "sized-opus", name: "Opus", description: null, efforts: [], defaultEffort: null, contextTokens: 1_000_000, inputTokens: 200_000, contextSizes: [200_000, 1_000_000], outputTokens: null, reasoning: null, tools: null, structuredOutput: null, imageInput: null },
  { id: "sized-gpt", name: "GPT", description: null, efforts: [], defaultEffort: null, contextTokens: 1_100_000, inputTokens: 272_000, contextSizes: [1_100_000, 272_000, 272_000], outputTokens: null, reasoning: null, tools: null, structuredOutput: null, imageInput: null },
  { id: "sized-plain", name: "Plain", description: null, efforts: [], defaultEffort: null, contextTokens: 128_000, inputTokens: 128_000, contextSizes: null, outputTokens: null, reasoning: null, tools: null, structuredOutput: null, imageInput: null },
];
const readModels = async (request: ModelCatalogModelsRequest): Promise<ModelCatalogModelsResponse> => {
  state.calls.push(request);
  const models = request.providerId === "sized"
    ? sizedModels
    : (state.empty ? [] : ["fast", "reasoning", ...Array.from({ length: state.listed }, (_, index) => `listed-${String(index).padStart(3, "0")}`)]).map(id => ({ id: `${request.providerId}-${id}`, name: `${id} model`, description: null, efforts: [],
      defaultEffort: null, contextTokens: null, inputTokens: null, outputTokens: null, reasoning: null, tools: null, structuredOutput: null, imageInput: null }));
  const reply = { status: state.status, epoch: state.replyEpoch, providerId: state.replyProvider ?? request.providerId, availability: "Ready", truncated: state.truncated, models };
  if (state.hold) await new Promise<void>(resolve => state.pending.push(resolve));
  return reply;
};
const result = { status: "ok", message: null, revision: "revision", line: null, column: null, providersApplied: 3, key: null };
const config = {
  providers: async () => ({ status: "ok", revision: "revision", defaultProvider: "first", startingProvider: "first", providers,
    providerTypes: ["openai-chat"], reasoningEfforts: [], permissionModes: [], typeDefaults: [], builtIn: [], unsupported: [] }),
  saveProvider: async (request: unknown) => { state.saved.push(request); return result; },
  deleteProvider: async () => result, addBuiltInProvider: async () => result, duplicateProvider: async () => result,
};
Object.assign(window, { modelsFixture: state });
const usage = {
  async reportFavorites(request: { keys: readonly string[] }) {
    state.favorites.push([...request.keys]);
    return { accepted: true };
  },
};
function FavoritesBridge() {
  useProviderFavoritesBridge("epoch", usage);
  return null;
}
createRoot(document.getElementById("root")!).render(<StrictMode><FavoritesBridge /><ProviderSettings epoch="epoch" config={config} readModels={readModels}
  readRuntime={async () => ({ status: "ok", epoch: "epoch", providers: [{ id: "sized", name: "sized", type: "openai-chat", enabled: true, isDefault: false, defaultModel: "sized-opus", availability: "Ready", reason: null, observedAt: null }], truncated: false })}
  probe={async request => ({ status: "ok", epoch: "epoch", providerId: request.providerId, availability: "Ready", reason: null })}
  filesApi={{ list: async () => ({ status: "ok", platform: "windows", locations: [] }), open: async () => ({ status: "ok" }), reveal: async () => ({ status: "ok" }) }}
  onOpenModels={() => {}} onOpenConfiguration={() => {}} /></StrictMode>);
