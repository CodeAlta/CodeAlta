// Disposable page: ProviderSettings alongside a composer model chip sharing one ProviderUpdateStore,
// with two managed Claude Code providers, one custom-command Claude Code provider, disabled providers,
// and two catalog-backed ACP plugin providers. Driven by providerSettingsUpdates.browser.test.ts.
import { StrictMode, useState } from "react";
import { createRoot } from "react-dom/client";
import { HTMLSelect } from "@blueprintjs/core";
import type { ClaudeCliInstallState, ClaudeCliStatusResponse, GlobalConfigProvider } from "#neoastra";
import { ComposerModelPicker } from "../ComposerModelPicker";
import { ComposerProviderPicker } from "../ComposerProviderPicker";
import { ComposerSelectionFields, ReasoningSlider } from "../ComposerSelection";
import { ProviderBrandsContext, providerBrands } from "../ProviderIcon";
import { ProviderSettings } from "../ProviderSettings";
import { createProviderUpdateStore, useProviderUpdate } from "./providerUpdates";

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>(res => { resolve = res; });
  return { promise, resolve };
}

function makeProvider(overrides: Partial<GlobalConfigProvider> & Pick<GlobalConfigProvider, "key" | "type" | "effectiveName">): GlobalConfigProvider {
  return {
    enabled: true,
    displayName: null,
    model: null,
    reasoningEffort: null,
    apiUrl: null,
    effectiveApiUrl: null,
    apiKeyEnv: null,
    hasApiKey: false,
    defaults: { displayName: overrides.effectiveName, model: null, reasoningEffort: null, apiUrl: null, apiKeyEnv: null },
    icon: null,
    color: null,
    anthropicApiKey: null,
    permissionMode: null,
    configDir: null,
    command: null,
    environment: null,
    modelsOrder: null,
    plugin: null,
    ...overrides,
  };
}

const providers: readonly GlobalConfigProvider[] = [
  makeProvider({ key: "claude-max", type: "claude-code", effectiveName: "Claude Max" }),
  makeProvider({ key: "claude-ultra", type: "claude-code", effectiveName: "Claude Ultra" }),
  makeProvider({ key: "claude-custom", type: "claude-code", effectiveName: "Claude Custom", command: "D:\\custom\\claude.exe" }),
  makeProvider({
    key: "antigravity-acp",
    type: "acp",
    effectiveName: "Google Antigravity",
    plugin: { iconData: null, tag: "ACP", values: [{ key: "agent", text: "antigravity" }] },
  }),
  makeProvider({
    key: "copilot-acp",
    type: "acp",
    effectiveName: "Copilot (ACP)",
    plugin: { iconData: null, tag: "ACP", values: [{ key: "agent", text: "copilot" }] },
  }),
  makeProvider({ key: "openai", type: "openai-responses", effectiveName: "OpenAI" }),
  makeProvider({ key: "claude-disabled", type: "claude-code", effectiveName: "Claude Disabled", enabled: false }),
  makeProvider({
    key: "gemini-disabled",
    type: "acp",
    effectiveName: "Gemini Disabled",
    enabled: false,
    plugin: { iconData: null, tag: "ACP", values: [{ key: "agent", text: "gemini" }] },
  }),
];

const pluginTypes = [{
  type: "acp",
  name: "ACP agent",
  tag: "ACP",
  catalogTitle: "ACP registry",
  hasAccount: true,
  hasCatalog: true,
  modelsOrder: "name_version",
  permissionModes: [],
  settings: [],
}];

const claudeStatus: { -readonly [K in keyof ClaudeCliStatusResponse]: ClaudeCliStatusResponse[K] } = {
  status: "ok",
  supported: true,
  version: "2.1.347",
  size: "158649548",
  pinnedPath: null,
  installedPath: "C:\\Users\\me\\.local\\bin\\claude.exe",
  installedVersion: "2.1.292",
  windows: true,
  home: "C:\\Users\\me",
};

const state = {
  claudeStatus,
  claudeReads: 0,
  claudeInstalls: 0,
  detailCalls: [] as string[],
  updateCalls: [] as string[],
  revalidateCalls: [] as string[],
  appliedCalls: 0,
  composerModelReloads: 0,
  failKeys: new Set<string>(),
  updatedPlugins: new Set<string>(),
  gateClaude: false,
  gatePlugin: false,
  busyClaude: false,
  switchHost: () => {},
  holdReply: false,
  reply: deferred<void>(),
  disconnectClaude: () => {},
  snapshot: { state: "idle", receivedBytes: "0", totalBytes: "0", error: null } as ClaudeCliInstallState,
  watches: 0,
  listings: 0,
  pluginGates: new Map<string, ReturnType<typeof deferred<void>>>(),
  tellClaude: (_next: ClaudeCliInstallState) => {},
  releaseClaude: () => {
    claudeStatus.pinnedPath = "C:\\Users\\me\\.alta\\cache\\claude-code\\2.1.347\\win-x64\\claude.exe";
    state.tellClaude({ state: "done", receivedBytes: "158649548", totalBytes: "158649548", error: null });
  },
  releasePlugin: (key: string) => {
    state.pluginGates.get(key)?.resolve();
  },
  setFailKey: (key: string, fail: boolean) => {
    if (fail) state.failKeys.add(key);
    else state.failKeys.delete(key);
  },
};

const versions: Readonly<Record<string, string>> = {
  "antigravity-acp": "1.4.0",
  "copilot-acp": "2.1.0",
  "gemini-disabled": "3.0.0",
};

const pluginDetails = async ({ key }: { expectedEpoch: string | null; key: string | null; signIn: boolean }) => {
  const id = key ?? "";
  state.detailCalls.push(id);
  const updated = state.updatedPlugins.has(id);
  return {
    status: "ok",
    summary: updated ? `${id}-${versions[id] ?? "new"} --acp` : `${id} --acp`,
    detail: null,
    update: updated ? null : (versions[id] ?? null),
    signInMethods: [],
  };
};

const pluginUpdate = async ({ key }: { expectedEpoch: string | null; key: string | null }) => {
  const id = key ?? "";
  state.updateCalls.push(id);
  return (async function* () {
    if (state.failKeys.has(id)) {
      yield { state: "failed", message: "network reset", received: null, total: null, key: id, status: "install_failed" };
      return;
    }
    yield { state: "progress", message: `Downloading ${id}`, received: 512 * 1024, total: 1024 * 1024, key: id, status: null };
    if (state.gatePlugin) {
      const gate = deferred<void>();
      state.pluginGates.set(id, gate);
      await gate.promise;
    }
    state.updatedPlugins.add(id);
    yield { state: "done", message: null, received: null, total: null, key: id, status: "ok" };
  })();
};

const store = createProviderUpdateStore({
  details: pluginDetails as never,
  update: pluginUpdate as never,
  revalidate: async ({ providerId }) => {
    if (providerId) state.revalidateCalls.push(providerId);
    return { status: "ok", epoch: "epoch", providerId: providerId ?? "", availability: "Ready", current: true } as never;
  },
});

const okResult = { status: "ok", message: null, revision: "rev-1", line: null, column: null, providersApplied: 1, key: null };
const config = {
  providers: async () => ({
    status: "ok",
    revision: `rev-${++state.listings}`,
    defaultProvider: "claude-ultra",
    startingProvider: "claude-ultra",
    providers: [...providers],
    providerTypes: ["claude-code", "acp", "openai-responses"],
    reasoningEfforts: ["low", "medium", "high"],
    permissionModes: [],
    typeDefaults: [],
    builtIn: [],
    unsupported: [],
    pluginTypes,
  }),
  saveProvider: async () => okResult,
  deleteProvider: async () => okResult,
  addBuiltInProvider: async () => okResult,
  duplicateProvider: async () => okResult,
};

const plugins = {
  pluginProviderDetails: pluginDetails,
  savePluginProvider: async () => okResult,
  pluginCatalog: async () => { throw new Error("unexpected"); },
  installPluginProvider: async () => { throw new Error("unexpected"); },
  updatePluginProvider: pluginUpdate,
  pluginProviderSignIn: async () => { throw new Error("unexpected"); },
} as unknown as NonNullable<Parameters<typeof ProviderSettings>[0]["plugins"]>;

const cli = {
  read: async () => {
    state.claudeReads++;
    return { ...claudeStatus };
  },
  check: async ({ providerKey }: { expectedEpoch: string | null; providerKey: string | null }) => ({
    status: "ok",
    providerKey,
    claude: true,
    executable: providerKey === "claude-custom" ? "D:\\custom\\claude.exe" : claudeStatus.pinnedPath ?? claudeStatus.installedPath,
    configDir: null,
    supported: true,
    version: claudeStatus.version,
    size: claudeStatus.size,
    windows: true,
    home: claudeStatus.home,
  }),
  install: async () => {
    state.claudeInstalls++;
    // The existing stream can still deliver a previous terminal snapshot while install is pending.
    if (state.busyClaude) state.tellClaude({ ...state.snapshot, state: "done" });
    state.tellClaude({ state: "downloading", receivedBytes: "79324774", totalBytes: "158649548", error: null });
    if (!state.gateClaude) state.releaseClaude();
    if (state.holdReply) await state.reply.promise;
    return { status: state.busyClaude ? "busy" : "ok" };
  },
  cancelInstall: async () => {
    state.tellClaude({ ...state.snapshot, state: "canceled" });
    return { status: "ok" };
  },
  watch: async (_request: object, options?: { signal?: AbortSignal }) => {
    state.watches++;
    const waiting = [state.snapshot];
    let wake = () => {};
    let closed = false;
    state.disconnectClaude = () => { closed = true; wake(); };
    state.tellClaude = next => { state.snapshot = next; waiting.push(next); wake(); };
    options?.signal?.addEventListener("abort", () => wake(), { once: true });
    return (async function* () {
      while (!closed && !options?.signal?.aborted) {
        if (waiting.length === 0) await new Promise<void>(resolve => { wake = resolve; });
        while (waiting.length > 0) yield waiting.shift()!;
      }
    })();
  },
};

const brands = providerBrands({
  providers: [{ id: "antigravity-acp", type: "acp", name: "Google Antigravity", enabled: true, isDefault: false, defaultModel: null, defaultReasoning: null }],
  providerBrands: [{ key: "antigravity-acp", type: "acp", name: "Google Antigravity", icon: null, color: null, tag: "ACP", hasCatalog: true }],
  plugins: [],
  providerRuntimeAvailable: true,
  pluginRuntimeAvailable: true,
  providersTruncated: false,
  pluginsTruncated: false,
});

function Harness() {
  const [epoch, setEpoch] = useState("epoch");
  state.switchHost = () => {
    state.snapshot = { ...state.snapshot, state: "idle" };
    state.holdReply = false;
    setEpoch("next");
  };
  const [models, setModels] = useState([{ id: "gemini-old", name: "Gemini Old", contextWindow: null }]);
  const composerUpdate = useProviderUpdate(epoch, "antigravity-acp", true, () => {
    state.composerModelReloads++;
    setModels([{ id: "gemini-new", name: "Gemini New", contextWindow: null }]);
  }, store);

  return <ProviderBrandsContext.Provider value={brands}>
    <div className="settings-dialog-content" style={{ height: "calc(100% - 80px)" }}>
      <ProviderSettings
        epoch={epoch}
        config={config}
        plugins={plugins}
        updateStore={store}
        cli={cli}
        readRuntime={async () => ({
          status: "ok",
          epoch,
          truncated: false,
          providers: providers.filter(provider => provider.enabled).map(provider => ({
            id: provider.key,
            availability: "Ready",
            reason: null,
            capabilities: null,
          })),
        }) as never}
        probe={async request => ({ status: "ok", epoch, providerId: request.providerId, availability: "Ready", reason: null })}
        filesApi={{ list: async () => ({ status: "ok", platform: "windows", locations: [] }), open: async () => ({ status: "ok" }), reveal: async () => ({ status: "ok" }) }}
        onApplied={() => { state.appliedCalls++; }}
        onOpenModels={() => {}}
        onOpenConfiguration={() => {}}
      />
    </div>
    <div className="prompt-surface" style={{ padding: "12px 24px", borderTop: "1px solid var(--line)" }}>
      <ComposerSelectionFields
        sessionId="composer-sync-test"
        providerUpdate={composerUpdate}
        summary={{
          agent: "Default",
          provider: "Google Antigravity",
          providerKey: "antigravity-acp",
          modelId: models[0].id,
          model: composerUpdate.phase === "probing" ? "Probing…" : models[0].name,
          reasoning: "High",
        }}
        agent={<HTMLSelect fill id="composer-agent-sync" value="default" onChange={() => undefined}><option value="default">Default</option></HTMLSelect>}
        provider={<ComposerProviderPicker id="composer-provider-sync" value="antigravity-acp" providers={[{ id: "antigravity-acp", name: "Google Antigravity" }]} onChange={() => undefined} />}
        model={<ComposerModelPicker id="composer-model-sync" value={models[0].id} models={models} providerKey="antigravity-acp" probing={composerUpdate.phase === "probing"} onChange={() => undefined} />}
        reasoning={<ReasoningSlider value="High" efforts={["Low", "High"]} onChange={() => undefined} />}
      />
    </div>
  </ProviderBrandsContext.Provider>;
}

document.documentElement.classList.add("bp6-dark");
Object.assign(window, { providerSettingsUpdatesFixture: state });
createRoot(document.getElementById("root")!).render(<StrictMode><Harness /></StrictMode>);
