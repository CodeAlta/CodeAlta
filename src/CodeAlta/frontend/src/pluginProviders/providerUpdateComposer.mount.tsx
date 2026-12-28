// Disposable page: the composer Agent chip and card with a pending plugin-provider update, progress bar, and probing state.
// Driven by providerUpdateComposer.browser.test.ts through `providerUpdateFixture`.
import { StrictMode, useMemo, useState } from "react";
import { createRoot } from "react-dom/client";
import { HTMLSelect } from "@blueprintjs/core";
import { ComposerModelPicker } from "../ComposerModelPicker";
import { ComposerProviderPicker } from "../ComposerProviderPicker";
import { ComposerSelectionFields, ReasoningSlider } from "../ComposerSelection";
import { ProviderBrandsContext, providerBrands } from "../ProviderIcon";
import { useNewSessionChoices } from "../newSessionChoices";
import { createMutationCapability } from "../sessionOperations";
import { catalog } from "./providerUpdateComposer.neoastra.mount";
import { PluginProviderPanel, type PluginProviderApi } from "./PluginProviderPanel";
import { createProviderUpdateStore, useProviderUpdate } from "./providerUpdates";

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>(res => { resolve = res; });
  return { promise, resolve };
}

const state = {
  finishProgress: deferred<void>(),
  finishUpdate: deferred<void>(),
  finishProbe: deferred<void>(),
  finishModels: deferred<void>(),
  finishDetails: deferred<void>(),
  holdModels: false,
  holdDetails: false,
  detailReads: 0,
  modelReads: 0,
  catalog,
  changed: 0,
  setSettings: (_show: boolean) => {},
  setEpoch: (_epoch: string) => {},
  failNext: false,
  updated: false,
  probed: false,
  updateCalls: 0,
  revalidateCalls: 0,
};

const store = createProviderUpdateStore({
  details: async () => ({ status: "ok", summary: "agy acp", detail: null, update: state.updated ? null : "1.4.0", signInMethods: [] }) as never,
  update: async () => (async function* () {
    state.updateCalls++;
    if (state.failNext) {
      state.failNext = false;
      yield { state: "failed", message: "network reset", received: null, total: null, status: "install_failed" };
      return;
    }
    yield { state: "progress", message: "Downloading", received: 500_000, total: 1_000_000 };
    await state.finishProgress.promise;
    yield { state: "progress", message: "Installing", received: 1_000_000, total: 1_000_000 };
    await state.finishUpdate.promise;
    state.updated = true;
    yield { state: "done", message: null, received: null, total: null, key: "agy", status: "ok" };
  })() as never,
  revalidate: async () => {
    state.revalidateCalls++;
    await state.finishProbe.promise;
    state.probed = true;
    return { status: "ok", epoch: "epoch", providerId: "agy", availability: "Ready", current: true } as never;
  },
});

const settingsApi: PluginProviderApi = {
  pluginProviderDetails: async () => {
    const updated = state.updated;
    state.detailReads++;
    if (!updated && state.holdDetails) await state.finishDetails.promise;
    return { status: "ok", summary: updated ? "agy-new" : "agy-old", update: updated ? null : "1.4.0", detail: null, signInMethods: [] };
  },
  updatePluginProvider: async () => { throw new Error("Expected the shared update stream"); },
  pluginProviderSignIn: async () => { throw new Error("Unexpected sign-in"); },
};

const inventory = {
  providers: [{ id: "agy", type: "acp", name: "Antigravity", enabled: true, isDefault: true, defaultModel: null, defaultReasoning: null }],
  providerBrands: [{ key: "AGY", type: "acp", name: "Antigravity", icon: null, color: null, tag: "ACP", hasCatalog: true }],
  plugins: [], providerRuntimeAvailable: true, pluginRuntimeAvailable: true, providersTruncated: false, pluginsTruncated: false,
};
const brands = providerBrands(inventory);

function Harness() {
  const [settings, setSettings] = useState(false);
  const [epoch, setEpoch] = useState("epoch");
  state.setSettings = setSettings;
  state.setEpoch = setEpoch;
  const capability = useMemo(() => createMutationCapability(epoch), [epoch]);
  const draft = useNewSessionChoices(epoch, null, null, inventory, true, capability);
  const { models, value: { modelId } } = draft;
  catalog.refreshing = draft.refreshingModels;
  const update = useProviderUpdate(epoch, "agy", !!brands.get("agy")?.hasCatalog, async () => {
    state.modelReads++;
    if (state.holdModels) await state.finishModels.promise;
    catalog.updated = true;
    await draft.reloadModels();
  }, store);
  const probing = update.phase === "probing";
  return <ProviderBrandsContext.Provider value={brands}>
    {settings && <div style={{ position: "absolute", top: 0, right: 0 }}>
      <PluginProviderPanel epoch={epoch} providerKey="AGY" api={settingsApi} updateStore={store}
        hasAccount capabilities={null} signedOut={false} blocked={null} onSignedIn={() => {}} onChanged={() => { state.changed++; }} />
    </div>}
    <div className="prompt-surface" style={{ padding: 260, display: "flex", justifyContent: "center", alignItems: "flex-end", height: "100%", boxSizing: "border-box" }}>
      <ComposerSelectionFields
        sessionId="test"
        providerUpdate={update}
        summary={{
          agent: "Default",
          provider: "Antigravity",
          providerKey: "agy",
          modelId,
          model: probing ? "Probing…" : models.find(m => m.id === modelId)?.name ?? modelId ?? "",
          reasoning: "High",
        }}
        agent={<HTMLSelect fill id="composer-agent-test" value="default" onChange={() => undefined}><option value="default">Default</option></HTMLSelect>}
        provider={<ComposerProviderPicker id="composer-provider-test" value="agy" providers={[{ id: "agy", name: "Antigravity" }]} onChange={() => undefined} />}
        model={<ComposerModelPicker id="composer-model-test" value={modelId} models={models} providerKey="agy" probing={probing} loading={draft.loadingModels}
          onOpen={() => void draft.refreshModels(120)} refreshing={draft.refreshingModels} onChange={id => draft.change("modelId", id)} />}
        reasoning={<ReasoningSlider value="High" efforts={["Low", "High"]} onChange={() => undefined} />}
      />
    </div>
  </ProviderBrandsContext.Provider>;
}

document.documentElement.classList.add("bp6-dark");
Object.assign(window, { providerUpdateFixture: state });
createRoot(document.getElementById("root")!).render(<StrictMode><Harness /></StrictMode>);
