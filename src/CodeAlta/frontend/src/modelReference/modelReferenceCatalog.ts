import { createContext, useCallback, useContext, useLayoutEffect, useRef, useState } from "react";
import { agentPrompts, modelCatalog, type AgentPromptEntry, type AgentPromptsListRequest, type AgentPromptsListResponse,
  type ModelCatalogModel, type ModelCatalogModelsRequest, type ModelCatalogModelsResponse,
  type ModelCatalogProvider, type ModelCatalogProvidersRequest, type ModelCatalogProvidersResponse } from "#neoastra";
import { HostReadsContext } from "../hostReadsContext";
import { isSignedOut } from "../providerForm";
import { maximumProviderModels } from "../providerModels";

/** Scope provided by the shell so Ctrl+M knows the host epoch and optional project id (null for global sessions). */
export type ModelReferenceScope = Readonly<{ epoch: string; projectId: string | null }>;

/** Provided wherever an editable owned session or new-session draft can reference models and agent prompts. */
export const ModelReferenceContext = createContext<ModelReferenceScope | null>(null);

/** RPC surface read by the picker; injectable for tests. */
export type ModelReferenceCatalogApi = Readonly<{
  providers: (request: ModelCatalogProvidersRequest, options: { signal: AbortSignal; timeoutMilliseconds: number }) => Promise<ModelCatalogProvidersResponse>;
  models: (request: ModelCatalogModelsRequest, options: { signal: AbortSignal; timeoutMilliseconds: number }) => Promise<ModelCatalogModelsResponse>;
  prompts: (request: AgentPromptsListRequest, options: { signal: AbortSignal; timeoutMilliseconds: number }) => Promise<AgentPromptsListResponse>;
}>;

/** Reason key for an enabled provider whose models are not listed. */
export type ProviderModelProblem = "signed_out" | "unavailable" | "failed";

/** Snapshot of providers, models, per-provider problems and agent prompts for one host epoch + project. */
export type ModelReferenceCatalogSnapshot = Readonly<{
  epoch: string;
  projectId: string | null;
  promptsFailed: boolean;
  providers: readonly ModelCatalogProvider[];
  models: ReadonlyMap<string, readonly ModelCatalogModel[]>;
  modelsOrder: ReadonlyMap<string, string | null>;
  problems: ReadonlyMap<string, ProviderModelProblem>;
  prompts: readonly AgentPromptEntry[];
  loadedAt: number;
  failed: boolean;
}>;

/** Freshness window (matching `revalidateModels(120)`): reopens show cached data at once and refresh quietly when older. */
export const catalogFreshnessMilliseconds = 120_000;
const requestTimeoutMilliseconds = 15_000;
const maximumProviders = 32;

const defaultApi: ModelReferenceCatalogApi = Object.freeze({
  providers: (request, options) => modelCatalog.providers(request, options),
  models: (request, options) => modelCatalog.models(request, options),
  prompts: (request, options) => agentPrompts.list(request, options),
});

type CachedModels = Readonly<{
  epoch: string;
  providers: readonly ModelCatalogProvider[];
  models: ReadonlyMap<string, readonly ModelCatalogModel[]>;
  modelsOrder: ReadonlyMap<string, string | null>;
  problems: ReadonlyMap<string, ProviderModelProblem>;
  loadedAt: number;
  failed: boolean;
}>;

type CachedPrompts = Readonly<{
  failed?: boolean;
  prompts: readonly AgentPromptEntry[];
  loadedAt: number;
}>;

/**
 * Window-level cache of provider/model inventories and per-project agent prompts, keyed by host epoch.
 * Reopening Ctrl+M renders cached rows immediately and refreshes in the background once stale.
 */
export function createModelReferenceCatalogCache(now: () => number = Date.now) {
  let modelsEntry: CachedModels | null = null;
  let modelsInFlight: { epoch: string; promise: Promise<CachedModels> } | null = null;
  const promptEntries = new Map<string, CachedPrompts>();
  const promptInFlight = new Map<string, Promise<CachedPrompts>>();

  const promptKey = (epoch: string, projectId: string | null) => `${epoch}\n${projectId ?? ""}`;

  function clearForEpoch(epoch: string) {
    if (modelsEntry && modelsEntry.epoch !== epoch) modelsEntry = null;
    if (modelsInFlight && modelsInFlight.epoch !== epoch) modelsInFlight = null;
    for (const key of [...promptEntries.keys()]) if (!key.startsWith(`${epoch}\n`)) promptEntries.delete(key);
    for (const key of [...promptInFlight.keys()]) if (!key.startsWith(`${epoch}\n`)) promptInFlight.delete(key);
  }

  function peek(epoch: string, projectId: string | null): ModelReferenceCatalogSnapshot | null {
    if (!modelsEntry || modelsEntry.epoch !== epoch) return null;
    const prompts = promptEntries.get(promptKey(epoch, projectId));
    return {
      epoch, projectId, promptsFailed: false,
      providers: modelsEntry.providers,
      models: modelsEntry.models,
      modelsOrder: modelsEntry.modelsOrder,
      problems: modelsEntry.problems,
      prompts: prompts?.prompts ?? [],
      loadedAt: prompts ? Math.min(modelsEntry.loadedAt, prompts.loadedAt) : modelsEntry.loadedAt,
      failed: modelsEntry.failed,
    };
  }

  function isFresh(epoch: string, projectId: string | null): boolean {
    const cached = peek(epoch, projectId);
    if (!cached || modelsInFlight || promptInFlight.has(promptKey(epoch, projectId))) return false;
    const prompts = promptEntries.get(promptKey(epoch, projectId));
    if (!prompts) return false;
    const current = now();
    return current - modelsEntry!.loadedAt < catalogFreshnessMilliseconds && current - prompts.loadedAt < catalogFreshnessMilliseconds;
  }

  async function loadModels(epoch: string, api: ModelReferenceCatalogApi, force: boolean): Promise<CachedModels> {
    clearForEpoch(epoch);
    if (!force && modelsInFlight?.epoch === epoch) return modelsInFlight.promise;
    if (!force && modelsEntry && now() - modelsEntry.loadedAt < catalogFreshnessMilliseconds) return modelsEntry;

    const controller = new AbortController();
    const options = { signal: controller.signal, timeoutMilliseconds: requestTimeoutMilliseconds };
    const promise = (async (): Promise<CachedModels> => {
      try {
        const reply = await api.providers({ expectedEpoch: epoch }, options);
        if (reply.status !== "ok" || reply.epoch !== epoch || !Array.isArray(reply.providers)) {
          return { epoch, providers: [], models: new Map(), modelsOrder: new Map(), problems: new Map(), loadedAt: now(), failed: true };
        }
        const providers = reply.providers.slice(0, maximumProviders).filter(provider => typeof provider.id === "string" && provider.id.length > 0 && typeof provider.name === "string");
        const enabled = providers.filter(provider => provider.enabled);
        const models = new Map<string, readonly ModelCatalogModel[]>();
        const modelsOrder = new Map<string, string | null>();
        const problems = new Map<string, ProviderModelProblem>();

        let stale = false;
        await Promise.all(enabled.map(async provider => {
          try {
            const page = await api.models({ expectedEpoch: epoch, providerId: provider.id }, options);
            if (page.epoch !== epoch || page.status === "stale_epoch") { stale = true; return; }
            if (page.status !== "ok") {
              problems.set(provider.id, isSignedOut(page.reason ?? provider.reason) ? "signed_out" : "unavailable");
              return;
            }
            if (page.providerId?.toLowerCase() !== provider.id.toLowerCase() || !Array.isArray(page.models)) {
              problems.set(provider.id, "failed");
              return;
            }
            const valid = page.models
              .slice(0, maximumProviderModels)
              .filter(model => typeof model.id === "string" && model.id.length > 0 && typeof model.name === "string");
            if (!valid.length) problems.set(provider.id, isSignedOut(provider.reason) ? "signed_out" : "unavailable");
            models.set(provider.id, valid);
            modelsOrder.set(provider.id, page.modelsOrder ?? null);
          } catch {
            problems.set(provider.id, isSignedOut(provider.reason) ? "signed_out" : "failed");
          }
        }));

        if (!stale) return { epoch, providers, models, modelsOrder, problems, loadedAt: now(), failed: false };
      } catch { /* The prompt list may still be available. */ }
      return { epoch, providers: [], models: new Map(), modelsOrder: new Map(), problems: new Map(), loadedAt: now(), failed: true };
    })();

    modelsInFlight = { epoch, promise };
    const entry = await promise;
    // Reset, a new epoch or a forced refresh can supersede this request while it waits.
    if (modelsInFlight?.promise === promise) {
      modelsInFlight = null;
      modelsEntry = entry.failed ? null : entry;
    }
    return entry;
  }

  async function loadPrompts(epoch: string, projectId: string | null, api: ModelReferenceCatalogApi, force: boolean): Promise<CachedPrompts> {
    clearForEpoch(epoch);
    const key = promptKey(epoch, projectId);
    const existing = promptEntries.get(key);
    const active = !force ? promptInFlight.get(key) : undefined;
    if (active) return active;
    if (!force && existing && now() - existing.loadedAt < catalogFreshnessMilliseconds) return existing;

    const controller = new AbortController();
    const promise = (async (): Promise<CachedPrompts> => {
      try {
        const reply = await api.prompts({ expectedEpoch: epoch, projectId }, { signal: controller.signal, timeoutMilliseconds: requestTimeoutMilliseconds });
        if (reply.status === "ok" && reply.projectId === projectId && Array.isArray(reply.prompts)) {
          return { prompts: reply.prompts, loadedAt: now() };
        }
      } catch { /* The models may still be available. */ }
      return { prompts: [], loadedAt: now(), failed: true };
    })();

    promptInFlight.set(key, promise);
    const entry = await promise;
    if (promptInFlight.get(key) === promise) {
      promptInFlight.delete(key);
      if (entry.failed) promptEntries.delete(key);
      else promptEntries.set(key, entry);
    }
    return entry;
  }

  async function read(epoch: string, projectId: string | null, api: ModelReferenceCatalogApi = defaultApi, force = false): Promise<ModelReferenceCatalogSnapshot> {
    const [modelData, promptData] = await Promise.all([
      loadModels(epoch, api, force),
      loadPrompts(epoch, projectId, api, force),
    ]);
    return {
      epoch, projectId, promptsFailed: !!promptData.failed,
      providers: modelData.providers,
      models: modelData.models,
      modelsOrder: modelData.modelsOrder,
      problems: modelData.problems,
      prompts: promptData.prompts,
      loadedAt: Math.min(modelData.loadedAt, promptData.loadedAt),
      failed: modelData.failed,
    };
  }

  function reset() {
    modelsEntry = null;
    modelsInFlight = null;
    promptEntries.clear();
    promptInFlight.clear();
  }

  return Object.freeze({ peek, isFresh, read, reset });
}

export type ModelReferenceCatalogCache = ReturnType<typeof createModelReferenceCatalogCache>;
export const sharedModelReferenceCatalogCache = createModelReferenceCatalogCache();

/** Loads and caches providers, models and agent prompts while the picker is open. */
export function useModelReferenceCatalog(
  scope: ModelReferenceScope | null,
  open: boolean,
  options?: { api?: ModelReferenceCatalogApi; cache?: ModelReferenceCatalogCache },
) {
  const hostReads = useContext(HostReadsContext);
  const cache = options?.cache ?? sharedModelReferenceCatalogCache;
  const api = options?.api ?? (hostReads ? { providers: hostReads.providers, models: defaultApi.models, prompts: defaultApi.prompts } : defaultApi);
  const apiRef = useRef(api);
  apiRef.current = api;

  const [snapshot, setSnapshot] = useState<ModelReferenceCatalogSnapshot | null>(null);
  const [loading, setLoading] = useState(false);
  const [refreshing, setRefreshing] = useState(false);
  const requestId = useRef(0);

  const load = useCallback((force: boolean) => {
    if (!scope) return;
    const cached = cache.peek(scope.epoch, scope.projectId);
    const id = ++requestId.current;
    setSnapshot(cached);
    if (!force && cache.isFresh(scope.epoch, scope.projectId)) {
      setLoading(false);
      setRefreshing(false);
      return;
    }
    if (force && apiRef.current.providers === hostReads?.providers) hostReads.providers.forget({ expectedEpoch: scope.epoch });
    setRefreshing(!!cached);
    setLoading(!cached);
    void cache.read(scope.epoch, scope.projectId, apiRef.current, force).then(result => {
      if (id !== requestId.current) return;
      setSnapshot(result);
      setLoading(false);
      setRefreshing(false);
    });
  }, [scope?.epoch, scope?.projectId, cache, hostReads]);

  useLayoutEffect(() => {
    if (!open || !scope) { setSnapshot(null); return; }
    load(false);
    return () => { requestId.current++; };
  }, [open, scope?.epoch, scope?.projectId, load]);

  const refresh = useCallback(() => { load(true); }, [load]);

  return {
    snapshot: open && snapshot?.epoch === scope?.epoch && snapshot?.projectId === scope?.projectId ? snapshot : null,
    loading,
    refreshing,
    refresh,
  };
}
