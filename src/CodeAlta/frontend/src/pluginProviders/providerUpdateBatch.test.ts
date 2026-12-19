import assert from "node:assert/strict";
import test from "node:test";
import type { ClaudeCliStatusResponse, GlobalConfigPluginProviderType, GlobalConfigProvider } from "#neoastra";
import { translate } from "../localization";
import { createProviderUpdateStore, emptyProviderUpdate, type ProviderUpdateState } from "./providerUpdates";
import {
  planProviderUpdates,
  pluginRuntimeKey,
  providerRowUpdate,
  providerRowUpdateBadge,
  providerUpdateBatchNotice,
  runProviderUpdateBatch,
  type ProviderUpdateBatchProgress,
} from "./providerUpdateBatch";

const t = (key: Parameters<typeof translate>[1], parameters?: Readonly<Record<string, string>>) => translate("en", key, parameters);

const acpType: GlobalConfigPluginProviderType = {
  type: "acp",
  name: "ACP agent",
  tag: "ACP",
  catalogTitle: "ACP registry",
  hasAccount: true,
  hasCatalog: true,
  modelsOrder: "name_version",
  permissionModes: [],
  settings: [],
};

const codexCliType: GlobalConfigPluginProviderType = {
  type: "codex-cli",
  name: "Codex CLI",
  tag: "Codex",
  catalogTitle: "Codex CLI",
  hasAccount: true,
  hasCatalog: true,
  modelsOrder: "provider",
  permissionModes: [],
  settings: [],
};

function provider(overrides: Partial<GlobalConfigProvider> & Pick<GlobalConfigProvider, "key" | "type" | "effectiveName">): GlobalConfigProvider {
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

const outdatedClaudeStatus: ClaudeCliStatusResponse = {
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

test("providerRowUpdate and providerRowUpdateBadge cover Claude Code and plugin states accurately", () => {
  const claude = provider({ key: "claude-max", type: "claude-code", effectiveName: "Claude Max" });
  const customClaude = provider({ key: "claude-custom", type: "claude-code", effectiveName: "Claude Custom", command: "D:\\bin\\claude.exe" });
  const disabledClaude = provider({ key: "claude-off", type: "claude-code", effectiveName: "Claude Off", enabled: false });
  const acp = provider({ key: "agy", type: "acp", effectiveName: "Google Antigravity" });
  const openai = provider({ key: "openai", type: "openai-responses", effectiveName: "OpenAI" });

  // Outdated managed Claude Code shows Update with installed -> target version tooltip.
  const claudeAvail = providerRowUpdate(claude, [acpType], emptyProviderUpdate, outdatedClaudeStatus, null);
  assert.equal(claudeAvail?.kind, "claude");
  assert.equal(claudeAvail?.phase, "available");
  assert.deepEqual(providerRowUpdateBadge(claudeAvail!, t, "en"), {
    phase: "available",
    label: "Update",
    title: "Update from 2.1.292 to 2.1.347",
  });

  // Missing Claude Code CLI shows Download with target version tooltip.
  const missingStatus = { ...outdatedClaudeStatus, installedPath: null, installedVersion: null };
  const claudeMissing = providerRowUpdate(claude, [acpType], emptyProviderUpdate, missingStatus, null);
  assert.deepEqual(providerRowUpdateBadge(claudeMissing!, t, "en"), {
    phase: "available",
    label: "Download",
    title: "Download 2.1.347",
  });

  // Downloading Claude Code CLI shows live Updating… badge with progress tooltip.
  const claudeDownloading = providerRowUpdate(claude, [acpType], emptyProviderUpdate, outdatedClaudeStatus, {
    state: "downloading",
    received: 52_428_800,
    total: 104_857_600,
    error: null,
  });
  assert.equal(claudeDownloading?.phase, "updating");
  const dlBadge = providerRowUpdateBadge(claudeDownloading!, t, "en");
  assert.equal(dlBadge.label, "Updating…");
  assert.match(dlBadge.title, /Downloading Claude Code 2\.1\.347/);

  // Custom command, disabled, pinned installed, and non-updatable built-ins produce no badge.
  assert.equal(providerRowUpdate(customClaude, [acpType], emptyProviderUpdate, outdatedClaudeStatus, null), null);
  assert.equal(providerRowUpdate(disabledClaude, [acpType], emptyProviderUpdate, outdatedClaudeStatus, null), null);
  assert.equal(providerRowUpdate(claude, [acpType], emptyProviderUpdate, { ...outdatedClaudeStatus, pinnedPath: "C:\\cache\\claude.exe" }, null), null);
  assert.equal(providerRowUpdate(openai, [acpType], emptyProviderUpdate, outdatedClaudeStatus, null), null);

  // Plugin provider available, updating, and probing states.
  const pluginAvailState: ProviderUpdateState = { ...emptyProviderUpdate, version: "1.4.0" };
  assert.equal(providerRowUpdate(acp, [{ ...acpType, hasCatalog: false }], pluginAvailState, null, null), null);
  const pluginAvail = providerRowUpdate(acp, [acpType], pluginAvailState, outdatedClaudeStatus, null);
  assert.deepEqual(providerRowUpdateBadge(pluginAvail!, t, "en"), {
    phase: "available",
    label: "Update",
    title: "Update to 1.4.0",
  });
  const pluginProbing = providerRowUpdate(acp, [acpType], { ...emptyProviderUpdate, phase: "probing" }, outdatedClaudeStatus, null);
  assert.deepEqual(providerRowUpdateBadge(pluginProbing!, t, "en"), {
    phase: "probing",
    label: "Probing…",
    title: "Probing…",
  });
  assert.equal(providerRowUpdate({ ...acp, enabled: false }, [acpType], pluginAvailState, outdatedClaudeStatus, null), null);
});

test("planProviderUpdates groups shared Claude Code providers into one task and preserves order", () => {
  const providers = [
    provider({ key: "claude-max", type: "claude-code", effectiveName: "Claude Max" }),
    provider({ key: "agy", type: "acp", effectiveName: "Google Antigravity", plugin: { iconData: null, tag: "ACP", values: [{ key: "agent", text: "antigravity" }] } }),
    provider({ key: "claude-ultra", type: "claude-code", effectiveName: "Claude Ultra" }),
    provider({ key: "claude-custom", type: "claude-code", effectiveName: "Claude Custom", command: "D:\\claude.exe" }),
    provider({ key: "claude-off", type: "claude-code", effectiveName: "Claude Off", enabled: false }),
    provider({ key: "copilot-acp", type: "acp", effectiveName: "Copilot (ACP)", plugin: { iconData: null, tag: "ACP", values: [{ key: "agent", text: "copilot" }] } }),
    provider({ key: "gemini-off", type: "acp", effectiveName: "Gemini", enabled: false }),
  ];
  const updates = new Map<string, ProviderUpdateState>([
    ["agy", { ...emptyProviderUpdate, version: "1.4.0" }],
    ["copilot-acp", { ...emptyProviderUpdate, version: "2.0.0" }],
    ["gemini-off", { ...emptyProviderUpdate, version: "3.0.0" }],
  ]);

  const plan = planProviderUpdates(providers, [acpType], key => updates.get(key) ?? emptyProviderUpdate, outdatedClaudeStatus, null);
  assert.equal(plan.totalProviders, 4);
  assert.equal(plan.tasks.length, 3, "two Claude Code providers collapse into one Claude task");
  assert.equal(plan.tasks[0].kind, "claude");
  assert.deepEqual(plan.tasks[0].providers, [
    { key: "claude-max", name: "Claude Max" },
    { key: "claude-ultra", name: "Claude Ultra" },
  ]);
  assert.equal(plan.tasks[1].kind, "plugin");
  assert.equal(plan.tasks[1].key, "agy");
  assert.equal(plan.tasks[1].runtimeKey, "acp:antigravity");
  assert.equal(plan.tasks[2].kind, "plugin");
  assert.equal(plan.tasks[2].key, "copilot-acp");
  assert.equal(plan.tasks[2].runtimeKey, "acp:copilot");
  assert.equal(pluginRuntimeKey(provider({ key: "codex-cli", type: "codex-cli", effectiveName: "Codex CLI" })), "codex-cli");
});

test("runProviderUpdateBatch deduplicates Claude CLI, re-checks shared plugin runtimes, and runs sequentially", async () => {
  const order: string[] = [];
  let claudeInstalls = 0;
  let sharedPluginUpdated = false;
  const acpUpdated = new Set<string>();
  let concurrentUpdates = 0;
  let maxConcurrentUpdates = 0;

  const store = createProviderUpdateStore({
    details: async ({ key }) => {
      if (key === "shared-a" || key === "shared-b") {
        return { status: "ok", summary: null, detail: null, update: sharedPluginUpdated ? null : "1.2.0", signInMethods: [] } as never;
      }
      return { status: "ok", summary: null, detail: null, update: acpUpdated.has(key ?? "") ? null : "1.4.0", signInMethods: [] } as never;
    },
    update: async ({ key }) => {
      concurrentUpdates++;
      maxConcurrentUpdates = Math.max(maxConcurrentUpdates, concurrentUpdates);
      order.push(`plugin:${key}`);
      return (async function* () {
        await new Promise(resolve => setImmediate(resolve));
        if (key === "shared-a" || key === "shared-b") sharedPluginUpdated = true;
        if (key) acpUpdated.add(key);
        concurrentUpdates--;
        yield { state: "done", message: null, received: null, total: null, key, status: "ok" };
      })() as never;
    },
    revalidate: async () => ({ status: "ok", epoch: "ep-1", providerId: "", availability: "Ready", current: true } as never),
  });

  const providers = [
    provider({ key: "claude-max", type: "claude-code", effectiveName: "Claude Max" }),
    provider({ key: "claude-ultra", type: "claude-code", effectiveName: "Claude Ultra" }),
    provider({ key: "shared-a", type: "codex-cli", effectiveName: "Codex A" }),
    provider({ key: "shared-b", type: "codex-cli", effectiveName: "Codex B" }),
    provider({ key: "agy-1", type: "acp", effectiveName: "Antigravity 1", plugin: { iconData: null, tag: "ACP", values: [{ key: "agent", text: "antigravity" }] } }),
    provider({ key: "agy-2", type: "acp", effectiveName: "Antigravity 2", plugin: { iconData: null, tag: "ACP", values: [{ key: "agent", text: "antigravity" }] } }),
  ];

  await Promise.all(["shared-a", "shared-b", "agy-1", "agy-2"].map(key => store.check("ep-1", key)));
  const plan = planProviderUpdates(providers, [acpType, codexCliType], key => store.get("ep-1", key), outdatedClaudeStatus, null);
  const progressEvents: ProviderUpdateBatchProgress[] = [];
  const reloaded: string[] = [];
  store.onProbed("ep-1", "shared-b", () => { reloaded.push("shared-b"); });

  const result = await runProviderUpdateBatch({
    plan,
    epoch: "ep-1",
    store,
    installClaudeCli: async () => {
      claudeInstalls++;
      order.push("claude");
      return { status: "ok" };
    },
    onProgress: progress => progressEvents.push(progress),
    shouldContinue: () => true,
  });

  assert.equal(claudeInstalls, 1, "Claude CLI is downloaded once for both Claude Code providers");
  assert.equal(maxConcurrentUpdates, 1, "plugin updates run sequentially");
  // shared-b was skipped because shared-a already satisfied its shared runtime, while agy-2 still updated its own config.
  assert.deepEqual(order, ["claude", "plugin:shared-a", "plugin:agy-1", "plugin:agy-2"]);
  assert.deepEqual(reloaded, ["shared-b"], "a satisfied sibling refreshes its own picker and panel");
  assert.equal(result.succeeded.length, 6);
  assert.equal(result.failedProviderCount, 0);
  assert.equal(result.claudeUpdated, true);
  assert.equal(result.pluginUpdated, true);
  assert.equal(progressEvents[0]?.current, 1);
  assert.equal(progressEvents[0]?.total, 6);
  assert.equal(progressEvents[0]?.currentLabel, null, "multi-provider Claude task uses null label for localized Claude Code CLI");

  const summary = providerUpdateBatchNotice(result, t);
  assert.equal(summary?.notice.intent, "success");
  assert.equal(summary?.notice.key, "Updated {count} providers.");
  assert.equal(summary?.notice.parameters?.count, "6");
});

test("runProviderUpdateBatch continues after failures and formats partial and full failure notices", async () => {
  const store = createProviderUpdateStore({
    details: async () => ({ status: "ok", summary: null, detail: null, update: "1.5.0", signInMethods: [] } as never),
    update: async ({ key }) => (async function* () {
      if (key === "agy") {
        yield { state: "failed", message: "network reset", received: null, total: null, status: "install_failed" };
        return;
      }
      yield { state: "done", message: null, received: null, total: null, key, status: "ok" };
    })() as never,
    revalidate: async () => ({ status: "ok", epoch: "ep-1", providerId: "", availability: "Ready", current: true } as never),
  });

  const providers = [
    provider({ key: "claude-max", type: "claude-code", effectiveName: "Claude Max" }),
    provider({ key: "claude-ultra", type: "claude-code", effectiveName: "Claude Ultra" }),
    provider({ key: "agy", type: "acp", effectiveName: "Google Antigravity" }),
    provider({ key: "copilot", type: "acp", effectiveName: "Copilot (ACP)" }),
  ];
  await Promise.all(["agy", "copilot"].map(key => store.check("ep-1", key)));
  const plan = planProviderUpdates(providers, [acpType], key => store.get("ep-1", key), outdatedClaudeStatus, null);

  const result = await runProviderUpdateBatch({
    plan,
    epoch: "ep-1",
    store,
    installClaudeCli: async () => ({ status: "failed", error: "network" }),
    onProgress: () => {},
    shouldContinue: () => true,
  });

  assert.deepEqual(result.succeeded.map(item => item.key), ["copilot"], "subsequent provider still succeeds after earlier failures");
  assert.equal(result.failedProviderCount, 3);
  assert.equal(result.failures.length, 2, "both Claude providers collapse into one Claude failure entry");

  const summary = providerUpdateBatchNotice(result, t);
  assert.equal(summary?.notice.intent, "warning");
  assert.equal(summary?.notice.key, "Updated {succeeded} of {total} providers; {failed} failed.");
  assert.deepEqual(summary?.notice.parameters, { succeeded: "1", total: "4", failed: "3" });
  assert.match(summary?.diagnostic ?? "", /Claude Code CLI: Claude Code could not be downloaded/);
  assert.match(summary?.diagnostic ?? "", /Google Antigravity: network reset/);
});

test("a rejected CLI request and a missing shared provider count as failures, not successes", async () => {
  const store = createProviderUpdateStore({
    details: async ({ key }) => ({ status: key === "missing" ? "not_found" : "ok", update: null } as never),
    update: async ({ key }) => (async function* () { yield { state: "done", key, status: "ok" }; })() as never,
    revalidate: async () => ({} as never),
  });
  const providers = ["claude", "first", "missing", "last"].map(key =>
    provider({ key, effectiveName: key, type: key === "claude" ? "claude-code" : "acp" }));
  for (const { key } of providers) store.observeDetails("e", key, { status: "ok", update: "2" });
  providers[3] = { ...providers[3], type: "codex-cli" };
  const plan = planProviderUpdates(providers, [acpType, codexCliType], key => store.get("e", key), outdatedClaudeStatus, null);
  const result = await runProviderUpdateBatch({
    plan, epoch: "e", store, shouldContinue: () => true, onProgress: () => {},
    installClaudeCli: async () => { throw new Error("offline"); },
  });
  assert.equal(result.failedProviderCount, 2);
  assert.deepEqual(result.succeeded.map(ref => ref.key), ["first", "last"]);
});

test("runProviderUpdateBatch stops starting queued items once shouldContinue returns false", async () => {
  let keepGoing = true;
  const started: string[] = [];
  const store = createProviderUpdateStore({
    details: async () => ({ status: "ok", summary: null, detail: null, update: "1.5.0", signInMethods: [] } as never),
    update: async ({ key }) => (async function* () {
      started.push(key ?? "");
      keepGoing = false;
      yield { state: "done", message: null, received: null, total: null, key, status: "ok" };
    })() as never,
    revalidate: async () => ({ status: "ok", epoch: "ep-1", providerId: "", availability: "Ready", current: true } as never),
  });

  const providers = [
    provider({ key: "agy", type: "acp", effectiveName: "Google Antigravity" }),
    provider({ key: "copilot", type: "acp", effectiveName: "Copilot (ACP)" }),
  ];
  await Promise.all(["agy", "copilot"].map(key => store.check("ep-1", key)));
  const plan = planProviderUpdates(providers, [acpType], key => store.get("ep-1", key), null, null);

  const result = await runProviderUpdateBatch({
    plan,
    epoch: "ep-1",
    store,
    installClaudeCli: async () => ({ status: "ok" }),
    onProgress: () => {},
    shouldContinue: () => keepGoing,
  });

  assert.deepEqual(started, ["agy"]);
  assert.equal(result.aborted, true);
});
