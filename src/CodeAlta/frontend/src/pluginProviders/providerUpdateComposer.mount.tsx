// Disposable page: the composer Agent chip and card with a pending plugin-provider update, progress bar, and probing state.
// Driven by providerUpdateComposer.browser.test.ts through `providerUpdateFixture`.
import { StrictMode, useState } from "react";
import { createRoot } from "react-dom/client";
import { HTMLSelect } from "@blueprintjs/core";
import { ComposerModelPicker } from "../ComposerModelPicker";
import { ComposerProviderPicker } from "../ComposerProviderPicker";
import { ComposerSelectionFields, ReasoningSlider } from "../ComposerSelection";
import { ProviderBrandsContext, type ProviderBrands } from "../ProviderIcon";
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

const brands: ProviderBrands = new Map([
  ["agy", { key: "agy", type: "acp", name: "Antigravity", tag: "ACP", hasCatalog: true }],
]);

const initialModels = [{ id: "gemini-old", name: "Gemini Old" }];
const updatedModels = [{ id: "gemini-new", name: "Gemini New" }];

function Harness() {
  const [models, setModels] = useState(initialModels);
  const [modelId, setModelId] = useState("gemini-old");
  const update = useProviderUpdate("epoch", "agy", true, async () => {
    setModels(updatedModels);
    setModelId("gemini-new");
  }, store);
  const probing = update.phase === "probing";
  return <ProviderBrandsContext.Provider value={brands}>
    <div className="prompt-surface" style={{ padding: 260, display: "flex", justifyContent: "center", alignItems: "flex-end", height: "100%", boxSizing: "border-box" }}>
      <ComposerSelectionFields
        sessionId="test"
        providerUpdate={update}
        summary={{
          agent: "Default",
          provider: "Antigravity",
          providerKey: "agy",
          modelId,
          model: probing ? "Probing…" : models.find(m => m.id === modelId)?.name ?? modelId,
          reasoning: "High",
        }}
        agent={<HTMLSelect fill id="composer-agent-test" value="default" onChange={() => undefined}><option value="default">Default</option></HTMLSelect>}
        provider={<ComposerProviderPicker id="composer-provider-test" value="agy" providers={[{ id: "agy", name: "Antigravity" }]} onChange={() => undefined} />}
        model={<ComposerModelPicker id="composer-model-test" value={modelId} models={models} providerKey="agy" probing={probing} onChange={setModelId} />}
        reasoning={<ReasoningSlider value="High" efforts={["Low", "High"]} onChange={() => undefined} />}
      />
    </div>
  </ProviderBrandsContext.Provider>;
}

document.documentElement.classList.add("bp6-dark");
Object.assign(window, { providerUpdateFixture: state });
createRoot(document.getElementById("root")!).render(<StrictMode><Harness /></StrictMode>);
