import { Button } from "@blueprintjs/core";
import { useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent } from "react";
import { globalConfig, type ModelCatalogModelsRequest, type ModelCatalogModelsResponse, type ModelCatalogProbeRequest, type ModelCatalogProbeResponse, type ModelCatalogProvidersRequest, type ModelCatalogProvidersResponse } from "#neoastra";
import { AdaptiveSettings } from "./AdaptiveSettings";
import { useShellLanguage } from "./shellLanguage";
import type { InventoryNotice } from "./inventoryNotice";
import { isSignedOut } from "./providerForm";
import { maximumProviderModels } from "./providerModels";
import type { ModelNextSend } from "./modelCatalog/ModelDetails";
import { ModelList, type ModelRefreshNotice } from "./modelCatalog/ModelList";
import { modelsTabs, modelsTabStatus, modelsTabTitles, type ModelsTab } from "./modelCatalog/modelsTabs";
import { ModelPickerSettings } from "./ModelPickerSettings";
import { ModelTierSettings, TiersNotRead, TiersProblem, type TierProviderSpaces } from "./ModelTierSettings";
import { tierStore, useTierReading, type TierStore } from "./modelTiers";

type ProvidersRead = (request: ModelCatalogProvidersRequest, options: { signal: AbortSignal; timeoutMilliseconds: number }) => Promise<ModelCatalogProvidersResponse>;
type ModelsRead = (request: ModelCatalogModelsRequest, options: { signal: AbortSignal; timeoutMilliseconds: number }) => Promise<ModelCatalogModelsResponse>;
type ModelsRefresh = (request: ModelCatalogProbeRequest, options: { signal: AbortSignal }) => Promise<ModelCatalogProbeResponse>;
type TierApi = Pick<typeof globalConfig, "saveModelTiers" | "saveAdaptive">;

/** The tab the page is asked to open on; each request is a new ticket, so that the same tab can be asked for twice. */
export type ModelsTabFocus = Readonly<{ tab: ModelsTab; ticket: number }>;

/**
 * Settings > Models, in tabs: Models (the models of every provider, in a list that fills the tab), Tiers (the model
 * tiers and the fallback) and Adaptive (its levels and their critics). The page reads the providers and their models
 * once for its three tabs.
 */
export function ModelCatalogPanel({ epoch, readProviders, readModels, refreshModels, target, readChoices, selections, pendingSend, pendingSelection, onApply, providerSpaces = null,
  focus = null, tierApi = globalConfig, store = tierStore }: ModelNextSend & {
  epoch: string | null; readProviders: ProvidersRead; readModels: ModelsRead; refreshModels: ModelsRefresh;
  /** The spaces of the providers, which the model tiers name; null when the host keeps no spaces. */
  providerSpaces?: TierProviderSpaces | null;
  /** The tab a link, the search of Settings or `alta settings open` asks for; without one, the page opens on Models. */
  focus?: ModelsTabFocus | null;
  tierApi?: TierApi; store?: TierStore;
}) {
  const { t } = useShellLanguage();
  const [tab, setTab] = useState<ModelsTab>(() => focus?.tab ?? modelsTabs[0]);
  const tabs = useRef<HTMLDivElement>(null);
  const [providers, setProviders] = useState<ModelCatalogProvidersResponse>();
  const [providersError, setProvidersError] = useState<InventoryNotice>("");
  const [pages, setPages] = useState<ReadonlyMap<string, ModelCatalogModelsResponse>>(new Map());
  const [modelErrors, setModelErrors] = useState<ReadonlyMap<string, InventoryNotice>>(new Map());
  const [loadingModels, setLoadingModels] = useState(false);
  const [refreshing, setRefreshing] = useState<ReadonlySet<string>>(new Set());
  const [refreshNotices, setRefreshNotices] = useState<readonly ModelRefreshNotice[]>([]);
  const refreshController = useRef<AbortController | null>(null);
  const tierReading = useTierReading(epoch, null, store);
  const tiers = tierReading.tiers;
  useEffect(() => { if (focus) setTab(focus.tab); }, [focus?.tab, focus?.ticket]);
  useEffect(() => {
    setProviders(undefined); setProvidersError(""); setPages(new Map()); setModelErrors(new Map());
    if (!epoch) return;
    const controller = new AbortController();
    void readProviders({ expectedEpoch: epoch }, { signal: controller.signal, timeoutMilliseconds: 15000 }).then(value => {
      if (controller.signal.aborted) return;
      if (value.epoch !== epoch || value.status !== "ok") {
        setProvidersError(value.status === "stale_epoch" || value.epoch !== epoch ? "Host identity changed. Reload required." : { key: "Model providers unavailable ({status}).", status: value.status }); return;
      }
      if (!Array.isArray(value.providers) || value.providers.length > 32 || value.providers.some(provider =>
        typeof provider.id !== "string" || !provider.id || provider.id.length > 256 || typeof provider.name !== "string")) {
        setProvidersError("Invalid provider inventory. Reload required."); return;
      }
      setProviders(value);
    }).catch(() => { if (!controller.signal.aborted) setProvidersError("Model provider inventory could not be read."); });
    return () => controller.abort();
  }, [epoch, readProviders]);
  const loadModels = useCallback(async (id: string, controller: AbortController) => {
    if (!epoch) return false;
    const fail = (notice: InventoryNotice) => {
      setPages(current => { const next = new Map(current); next.delete(id); return next; });
      setModelErrors(current => new Map(current).set(id, notice));
      return false;
    };
    try {
      const value = await readModels({ expectedEpoch: epoch, providerId: id }, { signal: controller.signal, timeoutMilliseconds: 15000 });
      if (controller.signal.aborted) return;
      if (value.epoch !== epoch || value.status === "stale_epoch") return fail("Host identity changed. Reload required.");
      if (value.status !== "ok") {
        // A signed-out account is not a failure: it lists its models once it is signed in.
        return fail(isSignedOut(value.reason) ? "Signed out: sign in on the Providers page to list its models."
          : { key: "Model inventory unavailable ({status}).", status: value.availability === "Unknown" ? value.status : value.availability });
      }
      if (value.providerId?.toLowerCase() !== id.toLowerCase() || !Array.isArray(value.models) || value.models.length > maximumProviderModels
        || value.models.some(model => typeof model.id !== "string" || !model.id || model.id.length > 256 || typeof model.name !== "string")) {
        return fail("Invalid model inventory. Reload required.");
      }
      setPages(current => new Map(current).set(id, value));
      setModelErrors(current => { const next = new Map(current); next.delete(id); return next; });
      return true;
    } catch { if (!controller.signal.aborted) return fail("Model inventory could not be read."); }
    return false;
  }, [epoch, readModels]);
  useEffect(() => {
    setPages(new Map()); setModelErrors(new Map());
    setLoadingModels(false); setRefreshing(new Set()); setRefreshNotices([]);
    if (!epoch || providers?.epoch !== epoch) return;
    const enabled = providers.providers.filter(provider => provider.enabled);
    if (!enabled.length) return;
    const controller = new AbortController();
    setLoadingModels(true);
    // One bounded read per enabled provider, in parallel; each result or failure is shown as it arrives.
    void Promise.all(enabled.map(provider => loadModels(provider.id, controller)))
      .finally(() => { if (!controller.signal.aborted) setLoadingModels(false); });
    return () => { controller.abort(); refreshController.current?.abort(); refreshController.current = null; };
  }, [epoch, providers, loadModels]);
  const activeProviders = providers?.epoch === epoch ? providers : undefined;
  /**
   * Reads again the models of the providers given, one after the other: the host runs one provider test at a time. A
   * provider that fails is said and the next one is read; a host that is busy or changed ends the run.
   */
  async function refresh(providerIds: readonly string[]) {
    const wanted = providerIds.filter(id => activeProviders?.providers.some(provider => provider.id === id && provider.enabled));
    if (!epoch || loadingModels || refreshController.current || wanted.length === 0) return;
    const controller = new AbortController(); refreshController.current = controller;
    setRefreshing(new Set(wanted)); setRefreshNotices([]);
    const failures: ModelRefreshNotice[] = [];
    // A provider that answered its test and then listed no model (signed out, unavailable) says why in its own line.
    let unlisted = false;
    const failed = (providerId: string, notice: InventoryNotice) => { failures.push({ providerId, notice, failed: true }); setRefreshNotices([...failures]); };
    try {
      for (const id of wanted) {
        try {
          // The host owns the refresh even if this page closes. No page timer abandons a slow provider.
          const reply = await refreshModels({ expectedEpoch: epoch, providerId: id }, { signal: controller.signal });
          if (controller.signal.aborted) return;
          if (reply.epoch !== epoch || reply.status === "stale_epoch" || (reply.status === "ok" && reply.providerId !== id)) {
            failed(id, "Host or provider identity changed. Reload required."); return;
          }
          if (reply.status === "busy") { failed(id, "A provider test is already running. Try again after it settles."); return; }
          if (reply.status !== "ok") failed(id, "Model refresh could not be completed.");
          else if (await loadModels(id, controller) === false) unlisted = true;
        } catch { if (!controller.signal.aborted) failed(id, "Model refresh could not be completed."); }
        if (controller.signal.aborted) return;
        setRefreshing(current => { const next = new Set(current); next.delete(id); return next; });
      }
      if (failures.length === 0 && !unlisted) setRefreshNotices([{ providerId: null, notice: "Models refreshed.", failed: false }]);
    } finally { if (refreshController.current === controller) { refreshController.current = null; setRefreshing(new Set()); } }
  }
  const models = useMemo(() => new Map([...pages].map(([id, page]) => [id, page.models])), [pages]);
  const modelCount = useMemo(() => [...pages.values()].reduce((sum, page) => sum + page.models.length, 0), [pages]);
  const truncated = [...pages.values()].some(value => value.truncated);
  // Left and Right move between the tabs, as in a list of tabs.
  function moveTab(event: KeyboardEvent<HTMLDivElement>) {
    const at = modelsTabs.indexOf(tab);
    const next = event.key === "ArrowRight" ? at + 1 : event.key === "ArrowLeft" ? at - 1 : event.key === "Home" ? 0 : event.key === "End" ? modelsTabs.length - 1 : null;
    if (next === null) return;
    event.preventDefault();
    const target = modelsTabs[(next + modelsTabs.length) % modelsTabs.length];
    setTab(target);
    tabs.current?.querySelector<HTMLElement>(`[data-models-tab="${target}"]`)?.focus();
  }
  return <main className="configuration-page model-catalog-page models-settings" aria-label={t("Models")}>
    <header className="page-heading"><span className="eyebrow">{t("Agent & models")}</span><h1>{t("Models")}</h1></header>
    {!epoch ? <>
      <ModelPickerSettings />
      <p role="status">{t("Catalog-only mode has no owned model inventory. Configured default model names are not a model list.")}</p>
    </> : <>
      <div className="models-tabs-frame">
        <div className="space-section-nav models-tabs" role="tablist" aria-label={t("Models")} ref={tabs} onKeyDown={moveTab}>
          {modelsTabs.map(item => {
            const status = modelsTabStatus(item, activeProviders && !(loadingModels && modelCount === 0) ? modelCount : null, tiers, t);
            return <Button key={item} variant="minimal" className="space-section-tab" role="tab" id={`models-tab-${item}`} data-models-tab={item}
              aria-selected={item === tab} aria-controls="models-panel" tabIndex={item === tab ? 0 : -1} active={item === tab}
              title={status ? `${t(modelsTabTitles[item])}: ${status}` : undefined} onClick={() => setTab(item)}>
              <span className="space-section-tab-title">{t(modelsTabTitles[item])}</span>
              {status && <span className="space-section-tab-status">{status}</span>}
            </Button>;
          })}
        </div>
      </div>
      <div className="models-panel" role="tabpanel" id="models-panel" aria-labelledby={`models-tab-${tab}`} data-models-panel={tab}>
        {tab === "models" && <ModelList epoch={epoch} providers={activeProviders?.providers} providersError={providersError} models={models} errors={modelErrors} truncated={truncated}
          loading={loadingModels} tiers={tiers} refreshing={refreshing} refreshNotices={refreshNotices} onRefresh={ids => void refresh(ids)} onOpenTab={setTab}
          nextSend={{ target, readChoices, selections, pendingSend, pendingSelection, onApply }} />}
        {tab === "tiers" && <ModelTierSettings epoch={epoch} providers={activeProviders?.providers ?? []} spaces={providerSpaces} models={models} api={tierApi} store={store} />}
        {/* Adaptive is changed once the tiers that hold it are read, as the tiers are: a switch over settings not read yet
            would save over them. While the file writes the tiers wrong, the host saves no Adaptive: the tab says where to repair them. */}
        {tab === "adaptive" && (!tiers ? <TiersNotRead reading={tierReading} /> : tiers.problem !== null ? <TiersProblem tiers={tiers} here={false} />
          : <AdaptiveSettings epoch={epoch} state={tiers} api={tierApi} store={store} providers={activeProviders?.providers ?? []} models={models} />)}
      </div>
    </>}
  </main>;
}
