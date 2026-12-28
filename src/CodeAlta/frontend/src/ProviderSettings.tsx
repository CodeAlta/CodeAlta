import { Fragment, useCallback, useEffect, useEffectEvent, useMemo, useRef, useState, useSyncExternalStore, type ReactNode } from "react";
import { Button, Callout, Card, CardList, Checkbox, FormGroup, HTMLSelect, InputGroup, Menu, MenuDivider, MenuItem, NonIdealState, PopoverNext, Section, SectionCard, Switch, Tab, Tabs, Tag, type Intent } from "@blueprintjs/core";
import { claudeCli as claudeCliClient, globalConfig, managedPolicy, modelCatalog, providerLogin, providerUsage, sandboxSettings, type GlobalConfigProviderDefaults, type GlobalConfigProvidersResponse, type ModelCatalogCapability, type ModelCatalogProbeRequest, type ModelCatalogProbeResponse,
  type ModelCatalogModel, type ModelCatalogProvidersRequest, type ModelCatalogProvidersResponse } from "#neoastra";
import { ProviderAccount } from "./ProviderAccount";
import { ProviderKeySecret } from "./secrets/ProviderKeySecret";
import { ProviderKeyVault } from "./secrets/ProviderKeyVault";
import { ProviderModelPicker } from "./ProviderModelPicker";
import { ProviderUsagePanel, type CodexInstallProgress, type CodexUsagePairing } from "./UsageLimits";
import { ManagedPolicyPanel } from "./managedPolicy/ManagedPolicyPanel";
import type { ManagedPolicyApi } from "./managedPolicy/managedPolicy";
import { ProviderModelVisibility } from "./ProviderModelVisibility";
import { hasSubscriptionUsage, mayHaveSubscriptionUsage } from "./subscriptionUsage";
import { providerDefault } from "./providerSignIn";
import { ActivitySpinner } from "./ActivitySpinner";
import { AppIcon, type IconName } from "./AppIcon";
import { providerBrand } from "./brands";
import { Logo, ProviderIcon } from "./ProviderIcon";
import { ProviderColorInput, ProviderIconPicker } from "./ProviderIconFields";
import { configReadNotice, configSaveNotice, type ConfigNotice } from "./configEditor";
import { isSignedOut, modelsOrderLabel, modelsOrders, providerEdit, providerForm, providerFormAfterUpdate, providerRules, providerFormDirty, providerProblem, providerProblemTab, providerStateProblem, requestLimit, runsOwnCli, usesAccountSignIn, validateProviderForm, type ProviderForm, type ProviderFormTab } from "./providerForm";
import { ProviderEnvironment } from "./ProviderEnvironment";
import { GuidedTour, type GuidedTourStep } from "./GuidedTour";
import { providerTourSteps, providerTourStorageKey, startsProviderTour } from "./providerTour";
import { SettingsFileLocations } from "./SettingsFileLocation";
import { useSettingsFiles, type SettingsFilesApi } from "./settingsFiles";
import { useShellLanguage } from "./shellLanguage";
import { ClaudeCodeCli, type ClaudeCliApi } from "./claudeCli/ClaudeCodeCli";
import { sameConfigDir } from "./claudeCli/claudeCli";
import { useClaudeCli } from "./claudeCli/cliDownload";
import { ResourceSpaceChip, type ResourceSpaces } from "./spaces/SpaceChips";
import { PluginProviderFields, pluginSettingsOf } from "./pluginProviders/PluginProviderFields";
import { PluginProviderPanel } from "./pluginProviders/PluginProviderPanel";
import { ProviderCatalogDialog } from "./pluginProviders/ProviderCatalogDialog";
import { pluginFieldsProblem, pluginSettingValues, pluginType } from "./pluginProviders/pluginProviderForm";
import { createProviderUpdateStore, emptyProviderUpdate, providerUpdates, type ProviderUpdateStore } from "./pluginProviders/providerUpdates";
import { planProviderUpdates, pluginRuntimeKey, providerRowUpdate, providerRowUpdateBadge, providerUpdateBatchNotice, runProviderUpdateBatch, type ProviderUpdateBatchProgress } from "./pluginProviders/providerUpdateBatch";
import { groupProviders, isFavoriteProvider, orderProviders, renameFavoriteProvider, setFavoriteProvider, useProviderListPreferences,
  type ProviderGroupKind, type ProviderListPreferences } from "./providerListOrder";
import type { MessageKey } from "./localization";
import { ProviderSandboxField, type SandboxScopeApi } from "./sandbox/SandboxScopeControls";
import { ProviderCodeModeField, type CodeModeScopeApi } from "./CodeModeScopeControls";
import { ContextSizeSelect } from "./sessionSettings/SessionOptionsFields";
import { offersContextSize, resolveProviderContextModel } from "./sessionSettings/sessionOptions";
import { compactTokens } from "./contextUsage";

type CallOptions = { signal: AbortSignal; timeoutMilliseconds: number };
const newProvider = "\u0000new";
const noopSubscribe = () => () => {};
const groupTitles: Readonly<Record<ProviderGroupKind, MessageKey>> = { favorites: "Favorites", enabled: "Enabled", disabled: "Disabled", others: "Other providers" };

// A text field that can be left to its default: blank shows the default as its placeholder with a "Default"
// tag, and an overridden value has a button that goes back to it. `unset` says what a blank field without a
// default stands for.
function DefaultedInput({ id, value, fallback, unset, disabled, onChange, icon }: {
  id: string; value: string; fallback: string | null; unset?: string; disabled: boolean; onChange: (value: string) => void;
  /** An icon at the start of the field that says what it holds. */
  icon?: IconName;
}) {
  const { t } = useShellLanguage();
  return <InputGroup id={id} value={value} disabled={disabled} spellCheck={false} onChange={event => onChange(event.target.value)}
    leftElement={icon ? <span className="provider-input-icon"><AppIcon name={icon} size={14} /></span> : undefined}
    placeholder={fallback ?? unset ?? t("Provider default")}
    rightElement={value ? <Button variant="minimal" size="small" disabled={disabled} icon={<AppIcon name="reset" size={13} />}
      aria-label={t("Use the default")} title={fallback ? t("Use the default: {value}", { value: fallback }) : t("Use the default")} onClick={() => onChange("")} />
      : <Tag minimal className="provider-default-tag">{t("Default")}</Tag>} />;
}

// The size of context of the new sessions of a provider, when their model offers it: one of the sizes of its default model, read from the provider once
// it is saved and ready (a read would start one that is not). Without a matching inventory model, a saved size can still be cleared; when a known model
// does not offer the saved size, keep the preference intact until the user clears it explicitly.
function ProviderContextSize({ epoch, providerId, model, value, disabled, readModels, onChange }: {
  epoch: string; providerId: string | null; model: string | null; value: number | null; disabled: boolean;
  readModels: typeof modelCatalog.models; onChange: (value: number | null) => void;
}) {
  const { t } = useShellLanguage();
  const [models, setModels] = useState<readonly ModelCatalogModel[] | null>(null);
  useEffect(() => {
    if (!providerId) return;
    const controller = new AbortController();
    void readModels({ expectedEpoch: epoch, providerId }, { signal: controller.signal, timeoutMilliseconds: 15_000 })
      .then(reply => { if (!controller.signal.aborted && reply.status === "ok") setModels(reply.models); }).catch(() => { /* Only the saved size is shown. */ });
    return () => controller.abort();
  }, [epoch, providerId, readModels]);
  const found = resolveProviderContextModel(models, model);
  const offered = found?.contextSizes ?? [];
  const inapplicable = Boolean(found && value != null && !offersContextSize(found, value));
  const sizes = found ? offered : value != null ? [value] : [];
  if (!sizes.length && !inapplicable) return null;
  const clearSaved = inapplicable && value != null ? <span className="provider-context-size-saved">
    {t("Saved size {value} does not apply to this model.", { value: compactTokens(String(value)) })}{" "}
    <Button variant="minimal" size="small" disabled={disabled} onClick={() => onChange(null)}>{t("Clear saved size")}</Button>
  </span> : undefined;
  if (!sizes.length) {
    return <FormGroup label={t("Context size")}>{clearSaved}</FormGroup>;
  }
  return <FormGroup label={t("Context size")} labelFor="provider-context-size" helperText={clearSaved}>
    <ContextSizeSelect id="provider-context-size" value={value} context={{ contextSizes: sizes, contextSize: found?.inputTokens }} disabled={disabled} onChange={onChange} />
  </FormGroup>;
}

// A group of fields of the form, under a title whose icon says what they are about.
// `immediate` marks a group whose choices are saved as they are made, not by Save and apply.
function FormSection({ icon, title, immediate = false, setting, children }: { icon: IconName; title: string; immediate?: boolean; setting?: string; children: ReactNode }) {
  const { t } = useShellLanguage();
  return <section className="provider-form-section" aria-label={title} data-setting={setting}>
    <header className="provider-form-section-title"><AppIcon name={icon} size={14} /><span>{title}</span>
      {immediate && <Tag minimal round title={t("This choice is saved as soon as it is made: Save and apply and Revert do not change it.")}>{t("Saved at once")}</Tag>}</header>
    <div className="provider-form-grid">{children}</div>
  </section>;
}

export type { ProviderFormTab };
export const providerSettingTabs: Readonly<Record<string, ProviderFormTab>> = Object.freeze({
  "providers.connection": "general", "providers.account": "general", "providers.new_sessions": "general",
  "providers.usage": "general", "providers.organization_policy": "general",
  "providers.sessions": "sessions", "providers.sandbox": "sessions", "providers.code_mode": "sessions",
  "providers.model_order": "models", "providers.hidden_models": "models",
  "providers.appearance": "advanced", "providers.claude_cli": "advanced", "providers.codex_cli": "advanced", "providers.acp_agent": "advanced",
});

/**
 * Settings page for model providers: the configured definitions on the left, an edit form on the right.
 * Saving writes the global configuration and re-registers the providers in the running host.
 */
export function ProviderSettings({ epoch, config = globalConfig, plugins = globalConfig, updateStore, login = providerLogin, usage = providerUsage, cli, readRuntime, readModels = modelCatalog.models, probe, onOpenModels, onOpenConfiguration, onApplied, guide = false, onGuideClosed, onOpenFile, filesApi, providerSessions, spaceScope = null, runInTerminal, sandbox = sandboxSettings, codeMode = globalConfig, initialProvider = null, focusTab = null, secretKeys = globalConfig, policy = managedPolicy }: {
  epoch: string; config?: Pick<typeof globalConfig, "providers" | "saveProvider" | "deleteProvider" | "addBuiltInProvider" | "duplicateProvider"> & Partial<Pick<typeof globalConfig, "setCodexUsageProvider">>;
  /** Moves the key of a provider into a secret of this machine; the host by default. */
  secretKeys?: Pick<typeof globalConfig, "keepKeyAsSecret" | "useSecretForKey">;
  /** The providers whose type a plugin runs (ACP agents): their form, their catalog and their sign-in; the host by default. */
  plugins?: Pick<typeof globalConfig, "savePluginProvider" | "pluginCatalog" | "installPluginProvider" | "pluginProviderDetails" | "updatePluginProvider" | "pluginProviderSignIn">;
  /** Shared plugin-provider update store synced with composers; defaults to the global store when using live RPCs. */
  updateStore?: ProviderUpdateStore | null;
  /** Runs a command in a terminal of the window: the sign-in of an agent that signs in in a terminal. */
  runInTerminal?: (command: string) => void;
  login?: Pick<typeof providerLogin, "status" | "login" | "logout">;
  /** The Claude Code CLI CodeAlta pins and its download; the host by default. */
  cli?: ClaudeCliApi;
  /** How many sessions use a provider, by its key: a change of the folder of its account asks first when it has some. */
  providerSessions?: (key: string) => number;
  /** Reads the usage of the subscription of a provider that has one. */
  usage?: Pick<typeof providerUsage, "read">;
  /** The policy of the organization a Copilot provider shows; the host's when not given. */
  policy?: ManagedPolicyApi;
  readRuntime: (request: ModelCatalogProvidersRequest, options: CallOptions) => Promise<ModelCatalogProvidersResponse>;
  readModels?: typeof modelCatalog.models;
  probe: (request: ModelCatalogProbeRequest, options: CallOptions) => Promise<ModelCatalogProbeResponse>;
  onOpenModels: () => void; onOpenConfiguration: () => void; onApplied?: () => void;
  /** The application started without an enabled provider: the setup guide starts by itself, the first time. */
  guide?: boolean; onGuideClosed?: () => void;
  /** Called once the code editor was asked to show the configuration file: the window leaves Settings. */
  onOpenFile?: () => void;
  /** Says where the configuration file is and opens it; the host by default. */
  filesApi?: SettingsFilesApi;
  /** The spaces of the providers, shown and changed beside each of them; null while there is only the default space. */
  spaceScope?: ResourceSpaces;
  /** The sandbox of a provider and of its models; the host by default, null where it is not offered. */
  sandbox?: SandboxScopeApi | null;
  /** The mode of Code Mode of a provider and of its models; the host by default, null where it is not offered. */
  codeMode?: CodeModeScopeApi | null;
  /** The provider selected when the page opens, as a link of Settings > Sandbox asks. */
  initialProvider?: string | null;
  /** The tab and optional provider-specific setting opened when Settings navigates to a provider setting. */
  focusTab?: Readonly<{ tab: ProviderFormTab; setting?: string | null; ticket: number }> | null;
}) {
  const { t, locale } = useShellLanguage();
  const page = useRef<HTMLElement>(null);
  const [tour, setTour] = useState(false);
  const guided = useRef(false);
  const [listing, setListing] = useState<GlobalConfigProvidersResponse | null>(null);
  // What the providers are doing, and why one is not ready when the host names a reason.
  const [availability, setAvailability] = useState<ReadonlyMap<string, Readonly<{ availability: string; reason: string | null; capabilities?: readonly ModelCatalogCapability[] | null }>>>(new Map());
  // The catalog of a provider type of a plugin that is open (the agents of the ACP registry), by its type.
  const [catalogType, setCatalogType] = useState<string | null>(null);
  const [selected, setSelected] = useState<string | null>(null);
  const [form, setForm] = useState<ProviderForm | null>(null);
  // The tab of the form that is shown; it stays when another provider is selected, so that providers are compared on one tab.
  const [tab, setTab] = useState<ProviderFormTab>(() => focusTab?.tab ?? "general");
  useEffect(() => { if (focusTab) setTab(focusTab.tab); }, [focusTab]);
  const [notice, setNotice] = useState<ConfigNotice | null>(null);
  const files = useSettingsFiles({ page: "config", epoch, projectId: null, onOpened: onOpenFile, setNotice, api: filesApi });
  const [diagnostic, setDiagnostic] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [busy, setBusy] = useState(false);
  const [probing, setProbing] = useState(false);
  const [confirmRemove, setConfirmRemove] = useState(false);
  const [generation, setGeneration] = useState(0);
  const [reloadCheckToken, setReloadCheckToken] = useState(0);
  const reloadRequested = useRef(false);
  const batchActive = useRef<{ changed: boolean } | null>(null);
  const [updatingAll, setUpdatingAll] = useState<ProviderUpdateBatchProgress | null>(null);
  const alive = useRef(true);
  const epochRef = useRef(epoch);
  epochRef.current = epoch;
  // After a save, select the saved provider once the refreshed listing arrives.
  const selectAfterLoad = useRef<string | null>(initialProvider);
  const listingEpoch = useRef<string | null>(null);
  useEffect(() => { alive.current = true; return () => { alive.current = false; }; }, []);
  useEffect(() => { batchActive.current = null; setUpdatingAll(null); }, [epoch]);
  const effectiveUpdateStore = useMemo(() => {
    if (updateStore !== undefined) return updateStore;
    if (plugins === globalConfig) return providerUpdates;
    return createProviderUpdateStore({
      details: (request, options) => plugins.pluginProviderDetails(request, options),
      update: (request, options) => plugins.updatePluginProvider(request, options),
      revalidate: (request, options) => modelCatalog.revalidate(request, options),
    });
  }, [updateStore, plugins.pluginProviderDetails, plugins.updatePluginProvider, plugins === globalConfig]);
  useSyncExternalStore(
    effectiveUpdateStore ? effectiveUpdateStore.subscribe : noopSubscribe,
    () => (effectiveUpdateStore ? effectiveUpdateStore.getRevision() : 0),
    () => 0,
  );
  const pluginBusy = !!effectiveUpdateStore?.isBusy(epoch);
  const writesBlocked = busy || loading || pluginBusy || !!updatingAll;
  // The order of the list: the favorite providers first, and the enabled ones before the disabled ones.
  const [listPreferences, changeList] = useProviderListPreferences();

  // A background reload can outlive a provider switch or further edits. Rebase the current draft on
  // the fresh listing, not the selection captured when the update or the request started.
  const applyListing = useEffectEvent((value: GlobalConfigProvidersResponse) => {
    const wanted = selectAfterLoad.current;
    selectAfterLoad.current = null;
    const preserve = listingEpoch.current === epoch && !wanted && !reloadRequested.current;
    listingEpoch.current = epoch;
    if (reloadRequested.current) {
      reloadRequested.current = false;
      setReloadCheckToken(token => token + 1);
    }
    setListing(value);
    if (preserve && selected === newProvider) return;
    const key = wanted ?? selected;
    const next = value.providers.find(provider => provider.key === key) ?? orderProviders(value.providers, listPreferences)[0];
    const refreshed = next ? providerForm(next, value.defaultProvider, value.providerTypes) : null;
    setSelected(next?.key ?? null);
    if (preserve && baseline && refreshed && selected === next?.key && baseline.type === refreshed.type) {
      setForm(edited => edited ? providerFormAfterUpdate(baseline, edited, refreshed) : refreshed);
    } else setForm(refreshed);
  });
  const loadProviders = useEffectEvent((signal: AbortSignal) => Promise.all([
    config.providers({ expectedEpoch: epoch }, { signal, timeoutMilliseconds: 15000 }),
    // Runtime availability is decoration: a failed read only leaves the status tags unknown.
    readRuntime({ expectedEpoch: epoch }, { signal, timeoutMilliseconds: 15000 }).catch(() => null),
  ]));
  useEffect(() => {
    const controller = new AbortController();
    const failed = (notice: ConfigNotice | null) => {
      if (listingEpoch.current !== epoch || reloadRequested.current) setListing(null);
      reloadRequested.current = false;
      setNotice(notice);
    };
    setLoading(true);
    void loadProviders(controller.signal).then(([value, runtime]) => {
      if (controller.signal.aborted) return;
      const failure = configReadNotice(value.status);
      if (failure) { failed(failure); return; }
      applyListing(value);
      setAvailability(new Map(runtime?.status === "ok" && runtime.epoch === epoch ? runtime.providers.map(provider => [provider.id.toLowerCase(), { availability: provider.availability, reason: provider.reason ?? null, capabilities: provider.capabilities ?? null }]) : []));
    }).catch(() => { if (!controller.signal.aborted) failed(configReadNotice("read_failed")); })
      .finally(() => { if (!controller.signal.aborted) setLoading(false); });
    return () => controller.abort();
  }, [epoch, generation]);

  const providers = listingEpoch.current === epoch ? listing?.providers ?? [] : [];
  const focusedTicket = useRef<number | null>(null);
  useEffect(() => {
    const targetSetting = focusTab?.setting;
    if (!targetSetting || !listing || !providers.length || focusedTicket.current === focusTab.ticket) return;
    focusedTicket.current = focusTab.ticket;
    const matches = targetSetting === "providers.claude_cli" ? (type: string) => runsOwnCli(type)
      : targetSetting === "providers.codex_cli" ? (type: string) => type === "codex-cli"
      : targetSetting === "providers.acp_agent" ? (type: string) => type === "acp"
      : null;
    if (!matches || (form && matches(form.type))) return;
    const candidate = orderProviders(providers, listPreferences).find(provider => matches(provider.type));
    if (!candidate) return;
    setSelected(candidate.key);
    setForm(providerForm(candidate, listing.defaultProvider, listing.providerTypes));
    setConfirmRemove(false);
  }, [focusTab, listing]);
  const groups = groupProviders(providers, listPreferences);
  const pluginTypes = listing?.pluginTypes ?? [];
  const catalogs = pluginTypes.filter(type => type.hasCatalog);
  const cliApi = cli ?? claudeCliClient;
  const needsClaudeCli = providers.some(provider => provider.enabled && runsOwnCli(provider.type) && !provider.command?.trim()) || (form !== null && runsOwnCli(form.type));
  const onClaudeInstalled = useCallback(() => {
    if (batchActive.current) { batchActive.current.changed = true; return; }
    const runEpoch = epochRef.current;
    void readRuntime({ expectedEpoch: runEpoch }, { signal: new AbortController().signal, timeoutMilliseconds: 15000 })
      .then(runtime => {
        if (!alive.current || epochRef.current !== runEpoch || runtime.status !== "ok" || runtime.epoch !== runEpoch) return;
        setAvailability(new Map(runtime.providers.map(provider => [provider.id.toLowerCase(), { availability: provider.availability, reason: provider.reason ?? null, capabilities: provider.capabilities ?? null }])));
      }, () => undefined);
    onApplied?.();
  }, [readRuntime, onApplied]);
  const claudeCliState = useClaudeCli(cliApi, epoch, needsClaudeCli, onClaudeInstalled);
  const catalogProviderKeys = useMemo(
    () => providers
      .filter(provider => provider.enabled && pluginType(pluginTypes, provider.type)?.hasCatalog)
      .map(provider => provider.key),
    [providers, pluginTypes],
  );
  const handledReloadToken = useRef(0);
  const selectedPluginPanelKey = selected && selected !== newProvider && form
    && providers.some(provider => provider.key === selected && provider.type === form.type && !!pluginType(pluginTypes, provider.type))
    ? selected.toLowerCase()
    : null;
  // Proactively check enabled catalog-backed plugin providers on open (using the shared store TTL/backoff) and force-recheck on Reload.
  useEffect(() => {
    if (!effectiveUpdateStore || !listing || listingEpoch.current !== epoch) return;
    const force = reloadCheckToken > handledReloadToken.current;
    handledReloadToken.current = reloadCheckToken;
    for (const key of catalogProviderKeys) {
      if (selectedPluginPanelKey === key.toLowerCase()) continue;
      void effectiveUpdateStore.check(epoch, key, force);
    }
  }, [epoch, effectiveUpdateStore, listing, catalogProviderKeys, selectedPluginPanelKey, reloadCheckToken]);
  // One notification per write or batch even if the initiating panel has since unmounted.
  const pluginChanged = useCallback(() => {
    if (batchActive.current) { batchActive.current.changed = true; return; }
    setGeneration(value => value + 1);
    onApplied?.();
  }, [onApplied]);
  const refreshPlugins = useEffectEvent((changedEpoch: string, keys: readonly string[]) => {
    if (changedEpoch !== epoch) return;
    if (!batchActive.current) {
      // An individual install can also satisfy other accounts' cached offers.
      const changed = new Set(keys.map(key => key.toLowerCase()));
      const runtimes = new Set(providers.filter(provider => changed.has(provider.key.toLowerCase())).map(pluginRuntimeKey));
      for (const provider of providers) {
        if (provider.enabled && !changed.has(provider.key.toLowerCase()) && runtimes.has(pluginRuntimeKey(provider))
          && pluginType(pluginTypes, provider.type)?.hasCatalog) void effectiveUpdateStore?.check(epoch, provider.key, true);
      }
    }
    pluginChanged();
  });
  useEffect(() => effectiveUpdateStore?.onChanged(refreshPlugins), [effectiveUpdateStore]);
  // Once the providers are listed, and only the first time nothing is enabled.
  useEffect(() => {
    if (!guide || !listing || guided.current) return;
    guided.current = true;
    let shown = false;
    try { shown = localStorage.getItem(providerTourStorageKey) !== null; } catch { /* Without storage the guide shows on each such start. */ }
    if (!startsProviderTour(listing.providers, shown)) { onGuideClosed?.(); return; }
    // Shown once: leaving it in any way, closing this window included, does not bring it back by itself.
    try { localStorage.setItem(providerTourStorageKey, "shown"); } catch { /* It may show again on a later start. */ }
    setTour(true);
  }, [guide, listing]);
  function closeTour() { setTour(false); onGuideClosed?.(); }
  const original = selected && selected !== newProvider ? providers.find(provider => provider.key === selected) ?? null : null;
  useEffect(() => setConfirmRemove(false), [selected]);
  // A provider selected from elsewhere (Open in a catalog, one just added at the end of the list) is brought into view.
  useEffect(() => {
    if (!selected || selected === newProvider) return;
    page.current?.querySelector(`[data-provider-key="${CSS.escape(selected)}"]`)?.scrollIntoView({ block: "nearest" });
  }, [selected, listing]);
  const baseline = listing && selected ? providerForm(original, listing.defaultProvider, listing.providerTypes) : null;
  const orderedProviders = orderProviders(providers, listPreferences);
  const getPluginUpdate = (key: string) => (effectiveUpdateStore ? effectiveUpdateStore.get(epoch, key) : emptyProviderUpdate);
  const updatePlan = planProviderUpdates(orderedProviders, pluginTypes, getPluginUpdate, claudeCliState.status, claudeCliState.install);
  const showUpdateAll = updatePlan.totalProviders > 0 || updatingAll !== null;
  const updateAllLabel = updatingAll
    ? (updatingAll.totalTasks > 1
        ? t("Updating {current}/{total}…", { current: String(updatingAll.current), total: String(updatingAll.total) })
        : t("Updating…"))
    : updatePlan.totalProviders > 1
      ? t("Update all ({count})", { count: String(updatePlan.totalProviders) })
      : t("Update all");
  const updateAllTitle = updatingAll
    ? t("Updating {provider}…", { provider: updatingAll.currentLabel ?? t("Claude Code CLI") })
    : t("Update {providers}", { providers: updatePlan.providers.map(provider => provider.name).join(", ") });
  const dirty = !!form && !!baseline && providerFormDirty(form, baseline);
  const modelProvider = original?.enabled && form && baseline
    && (["key", "type", "enabled", "apiUrl", "apiKeyEnv", "apiKey", "clearApiKey"] as const).every(field => form[field] === baseline[field]) ? original.key : null;
  // A provider whose type a plugin runs: its plugin declares its settings, its catalog and its sign-in.
  const formPlugin = form ? pluginType(pluginTypes, form.type) : null;
  const problem = form ? validateProviderForm(form, providers, original?.key ?? null) ?? (formPlugin ? pluginFieldsProblem(formPlugin, form.plugin) : null) : null;
  const status = (key: string, enabled: boolean): { label: string; intent: Intent } => {
    if (!enabled) return { label: t("Disabled"), intent: "none" };
    const state = availability.get(key.toLowerCase());
    // A provider whose account is signed out is not broken: it waits for a sign-in.
    if (isSignedOut(state?.reason)) return { label: t("Signed out"), intent: "warning" };
    const value = state?.availability;
    return { label: value ?? t("Not loaded"), intent: value === "Ready" ? "success" : value === "Failed" || value === "Unsupported" ? "danger" : value ? "warning" : "none" };
  };
  // The modes a provider that runs an agent starts its sessions in: those of its plugin, or of the CLI; null for a provider that has none.
  const permissionModes = !form ? null : formPlugin ? (formPlugin.permissionModes.length > 0 ? formPlugin.permissionModes.filter(mode => mode !== "default") : null)
    : runsOwnCli(form.type) ? listing?.permissionModes ?? [] : null;
  // A tab that holds the field that keeps the form from being saved is marked while another one is shown.
  const problemTab = dirty ? providerProblemTab(problem) : null;
  const tabTitle = (id: ProviderFormTab, icon: IconName, label: MessageKey) => <span className="provider-form-tab" data-problem={problemTab === id && tab !== id ? "" : undefined}
    title={problemTab === id && tab !== id && problem ? t(problem) : undefined}>
    <AppIcon name={icon} size={14} />{t(label)}</span>;
  const signedOut = original && original.type === form?.type && isSignedOut(availability.get(original.key.toLowerCase())?.reason);
  // What the form says of the state of the saved provider, above its fields: why it is not ready, and what to do.
  const stateProblem = original && original.type === form?.type ? providerStateProblem(availability.get(original.key.toLowerCase()), original.enabled) : null;
  function choose(key: string) {
    if (busy || key === selected || !listing) return;
    setSelected(key); setNotice(null); setDiagnostic(null);
    // A new provider starts with its key, its type and its connection.
    if (key === newProvider) setTab("general");
    setForm(providerForm(key === newProvider ? null : providers.find(provider => provider.key === key) ?? null, listing.defaultProvider, listing.providerTypes));
  }
  const edit = (change: Partial<ProviderForm>) => setForm(current => current ? { ...current, ...change } : current);
  // What a blank field falls back to: this provider's built-in values, then its adapter type's.
  const fallback = (field: keyof GlobalConfigProviderDefaults) => form ? providerDefault(field, form.type, original, listing?.typeDefaults ?? []) : null;
  // The icon of the provider as the form has it, before it is saved: the one found for it, and the one chosen.
  const logoSource = form ? { key: form.key, type: form.type, name: form.displayName || fallback("displayName"), apiUrl: form.apiUrl || fallback("apiUrl") || original?.effectiveApiUrl,
    iconData: original?.type === form.type ? original.plugin?.iconData : null } : null;
  const automaticLogo = logoSource && providerBrand(logoSource);
  const shownLogo = logoSource && providerBrand({ ...logoSource, icon: form!.icon, color: form!.color });

  async function settle(run: () => Promise<{ status: string; message: string | null; providersApplied: number }>, select: string | null, saved?: () => void) {
    setBusy(true); setNotice(null); setDiagnostic(null);
    try {
      const result = await run();
      if (!alive.current) return;
      setNotice(configSaveNotice(result, true)); setDiagnostic(result.message);
      if (result.status === "ok" || result.status === "apply_failed") { saved?.(); selectAfterLoad.current = select; setGeneration(value => value + 1); onApplied?.(); }
    } catch {
      if (alive.current) setNotice({ key: "The save did not complete; reload to see what is on disk.", intent: "danger" });
    } finally { if (alive.current) setBusy(false); }
  }
  // The sessions of a provider whose account folder changes keep their conversations in the old folder.
  const movedSessions = original && form && runsOwnCli(form.type) && original.type === form.type && !sameConfigDir(original.configDir, form.configDir)
    ? providerSessions?.(original.key) ?? 0 : 0;
  const [confirmFolder, setConfirmFolder] = useState(false);
  function save() {
    if (!form || !listing || problem || writesBlocked) return;
    setConfirmFolder(false);
    // A favorite given another key stays a favorite.
    const renamed = (key: string | null) => () => { if (original && key) changeList(current => renameFavoriteProvider(current, original.key, key)); };
    if (formPlugin) {
      const optional = (value: string) => value.trim() ? value.trim() : null;
      const key = form.key.trim().toLowerCase();
      void settle(() => plugins.savePluginProvider({ expectedEpoch: epoch, expectedRevision: listing.revision, originalKey: original?.key ?? null, key, type: form.type,
        enabled: form.enabled, displayName: optional(form.displayName), model: optional(form.model), reasoningEffort: optional(form.reasoningEffort),
        values: pluginSettingValues(formPlugin, form.plugin), makeDefault: form.makeDefault, icon: optional(form.icon)?.toLowerCase() ?? null,
        color: optional(form.color), permissionMode: optional(form.permissionMode), modelsOrder: optional(form.modelsOrder),
        ...providerRules(form, original ? baseline : null), contextSize: form.contextSize, maxConcurrentRequests: requestLimit(form.maxConcurrentRequests) },
        { timeoutMilliseconds: 60000 }), key, renamed(key));
      return;
    }
    const wire = providerEdit(form, original ? baseline : null);
    void settle(() => config.saveProvider({ expectedEpoch: epoch, expectedRevision: listing.revision, originalKey: original?.key ?? null,
      provider: wire, makeDefault: form.makeDefault, applyProviders: true }, { timeoutMilliseconds: 60000 }), wire.key, renamed(wire.key));
  }
  // A provider CodeAlta knows: it is added as CodeAlta ships it, and shown so that its credential can be given.
  function addBuiltIn(key: string) {
    if (!listing || busy) return;
    void settle(() => config.addBuiltInProvider({ expectedEpoch: epoch, expectedRevision: listing.revision, key }, { timeoutMilliseconds: 60000 }), key);
  }
  // Another account of the same type: a copy without the folder of the account, selected for the user to give it one.
  function duplicate() {
    if (!original || !listing || busy || dirty) return;
    setBusy(true); setNotice(null); setDiagnostic(null);
    void config.duplicateProvider({ expectedEpoch: epoch, expectedRevision: listing.revision, key: original.key }, { timeoutMilliseconds: 60000 })
      .then(result => {
        if (!alive.current) return;
        setNotice(configSaveNotice(result, true)); setDiagnostic(result.message);
        if (result.status === "ok" || result.status === "apply_failed") { selectAfterLoad.current = result.key ?? null; setGeneration(value => value + 1); onApplied?.(); }
      }, () => { if (alive.current) setNotice({ key: "The save did not complete; reload to see what is on disk.", intent: "danger" }); })
      .finally(() => { if (alive.current) setBusy(false); });
  }
  function remove() {
    if (!original || !listing || busy) return;
    setConfirmRemove(false);
    const key = original.key;
    void settle(() => config.deleteProvider({ expectedEpoch: epoch, expectedRevision: listing.revision, key, applyProviders: true },
      { timeoutMilliseconds: 60000 }), null, () => changeList(current => setFavoriteProvider(current, key, false)));
  }
  async function test() {
    if (!original || probing || dirty) return;
    setProbing(true); setNotice(null); setDiagnostic(null);
    try {
      const reply = await probe({ expectedEpoch: epoch, providerId: original.key }, { signal: new AbortController().signal, timeoutMilliseconds: 45000 });
      if (!alive.current) return;
      if (reply.status === "ok" && reply.epoch === epoch) {
        const id = original.key.toLowerCase();
        setAvailability(current => new Map(current).set(id, { availability: reply.availability, reason: reply.reason ?? null, capabilities: current.get(id)?.capabilities ?? null }));
        // What an agent can do is known once it ran: the listing of the runtime has it after the test.
        void readRuntime({ expectedEpoch: epoch }, { signal: new AbortController().signal, timeoutMilliseconds: 15000 }).then(runtime => {
          const provider = runtime.status === "ok" && runtime.epoch === epoch ? runtime.providers.find(value => value.id.toLowerCase() === id) : undefined;
          if (alive.current && provider?.capabilities)
            setAvailability(current => new Map(current).set(id, { availability: provider.availability, reason: provider.reason ?? null, capabilities: provider.capabilities ?? null }));
        }, () => undefined);
        const cause = providerProblem(reply.reason);
        setNotice(cause ? { key: cause, parameters: { provider: original.effectiveName }, intent: "warning" }
          : { key: "Completed test for {id}: {availability}. This is provider initialization, not an authentication guarantee.",
            parameters: { id: original.key, availability: reply.availability }, intent: reply.availability === "Ready" ? "success" : "warning" });
      } else setNotice({ key: reply.status === "busy" ? "A provider test is already running. Try again after it settles." : "Provider test could not be confirmed.", intent: "warning" });
    } catch { if (alive.current) setNotice({ key: "Provider test could not be confirmed.", intent: "warning" }); }
    finally { if (alive.current) setProbing(false); }
  }

  async function updateAll() {
    if (batchActive.current || writesBlocked || probing || claudeCliState.running || updatePlan.totalProviders === 0) return;
    const batch = { changed: false };
    batchActive.current = batch;
    const runEpoch = epoch;
    const isCurrent = () => alive.current && epochRef.current === runEpoch && batchActive.current === batch;
    setNotice(null);
    setDiagnostic(null);
    try {
      const result = await runProviderUpdateBatch({
        plan: updatePlan,
        epoch: runEpoch,
        store: effectiveUpdateStore,
        installClaudeCli: claudeCliState.installAndWait,
        onProgress: progress => { if (isCurrent()) setUpdatingAll(progress); },
        shouldContinue: isCurrent,
      });
      if (!isCurrent()) return;
      if (batch.changed || result.pluginUpdated || result.claudeUpdated) {
        setGeneration(value => value + 1);
        onApplied?.();
      }
      const summary = providerUpdateBatchNotice(result, t);
      if (summary) {
        setNotice(summary.notice);
        setDiagnostic(summary.diagnostic);
      }
    } finally {
      if (isCurrent()) {
        batchActive.current = null;
        setUpdatingAll(null);
      }
    }
  }

  const tourSteps: GuidedTourStep[] = !tour || !listing ? [] : providerTourSteps(providers).map(step => ({
    id: step.id, title: t(step.title, step.parameters), body: t(step.body, step.parameters), placement: step.target === "account" ? "top" : "right",
    // The provider and its sign-in are on the first tab.
    enter: step.provider === null ? undefined : () => { setTab("general"); choose(step.provider!); },
    target: () => page.current?.querySelector(step.target === "list" ? ".provider-settings-list" : step.target === "account" ? ".provider-account"
      : `[data-provider-key="${CSS.escape(step.provider ?? "")}"]`) ?? null,
  }));

  const codexCliProviders = providers.filter(provider => provider.type === "codex-cli").map(provider => ({ key: provider.key, name: provider.effectiveName, enabled: provider.enabled }));
  const codexUsagePairing: CodexUsagePairing | undefined = original && original.type === "codex" && form?.type === "codex"
    ? {
      linkedProvider: original.codexCliProvider ?? null,
      cliProviders: codexCliProviders,
      canAddCliProvider: catalogs.some(type => type.type === "codex-cli"),
      disabled: writesBlocked,
      onLink: async cliProviderKey => {
        if (!listing || !config.setCodexUsageProvider) return false;
        const reply = await config.setCodexUsageProvider({ expectedEpoch: epoch, expectedRevision: listing.revision, key: original.key, codexCliProvider: cliProviderKey }, { timeoutMilliseconds: 30000 });
        if (!alive.current) return false;
        if (reply.status === "ok" || reply.status === "apply_failed") {
          selectAfterLoad.current = original.key;
          setGeneration(value => value + 1);
          return true;
        }
        return false;
      },
      onOpenProvider: cliProviderKey => { setTab("general"); choose(cliProviderKey); },
      onAddCliProvider: async (onProgress: (progress: CodexInstallProgress) => void) => {
        const events = await plugins.installPluginProvider({ expectedEpoch: epoch, type: "codex-cli", entryId: "codex-cli" }, { timeoutMilliseconds: 900000 });
        let createdKey: string | null = null;
        let failureReason: string | null = null;
        for await (const event of events) {
          if (!alive.current) return null;
          if (event.state === "progress") onProgress({ message: event.message, received: event.received, total: event.total });
          else if (event.state === "done" && event.key) createdKey = event.key;
          else failureReason = event.message ?? event.status ?? "failed";
        }
        if (!alive.current) return null;
        if (!createdKey) return t("{name} could not be added: {reason}", { name: t("Codex CLI"), reason: failureReason ?? "failed" });
        if (config.setCodexUsageProvider) {
          await config.setCodexUsageProvider({ expectedEpoch: epoch, expectedRevision: null, key: original.key, codexCliProvider: createdKey }, { timeoutMilliseconds: 30000 }).catch(() => undefined);
        }
        if (!alive.current) return null;
        setTab("general");
        selectAfterLoad.current = createdKey;
        setGeneration(value => value + 1);
        onApplied?.();
        return null;
      },
    }
    : undefined;

  return <main ref={page} className="configuration-page provider-settings" aria-label={t("Provider management")}>
    <header className="page-heading provider-settings-heading">
      <div><span className="eyebrow">{t("Agent & models")}</span><h1>{t("Providers")}</h1>
        <p>{t("Model providers CodeAlta can use. Saving writes the global configuration and applies it to the running app.")}</p></div>
      <div className="provider-settings-actions">
        {(loading || busy) && <ActivitySpinner size={14} />}
        <Button variant="minimal" icon={<AppIcon name="question" size={15} />} disabled={!listing || tour} aria-label={t("Setup guide")} title={t("Setup guide")} onClick={() => setTour(true)} />
        {showUpdateAll && <Button intent="primary" variant="outlined" className="provider-settings-update-all"
          icon={updatingAll ? <ActivitySpinner size={14} /> : <AppIcon name="download" size={15} />}
          disabled={writesBlocked || probing || claudeCliState.running || updatePlan.totalProviders === 0}
          aria-live="polite" title={updateAllTitle} onClick={event => {
            if (event.detail === 0) page.current?.querySelector<HTMLElement>("[aria-current] .provider-settings-name")?.focus({ preventScroll: true });
            void updateAll();
          }}>{updateAllLabel}</Button>}
        <Button icon={<AppIcon name="refresh" size={15} />} disabled={writesBlocked}
          onClick={() => { setGeneration(value => value + 1); reloadRequested.current = true; if (needsClaudeCli) claudeCliState.refresh(); spaceScope?.refresh?.(); }}>{t("Reload")}</Button>
        {listing && (listing.builtIn.length > 0 || catalogs.length > 0)
          // The providers CodeAlta knows and the user does not have yet are offered first: one click adds one with its key and type.
          ? <PopoverNext placement="bottom-end" content={<Menu className="provider-add-menu" aria-label={t("Add provider")}>
              {listing.builtIn.length > 0 && <MenuDivider title={t("Built-in providers")} />}
              {listing.builtIn.map(entry => <MenuItem key={entry.key} icon={<ProviderIcon providerKey={entry.key} known={{ type: entry.type, name: entry.name }} size={15} fallback="model" />} text={entry.name} label={entry.type} disabled={writesBlocked}
                onClick={() => addBuiltIn(entry.key)} />)}
              {/* The catalogs of the plugins: the agents of the ACP registry, added in one step. */}
              {catalogs.length > 0 && <MenuDivider title={t("Agents")} />}
              {catalogs.map(type => <MenuItem key={type.type} icon={<AppIcon name="plugin" size={15} />} text={t("{title}…", { title: type.catalogTitle ?? type.name })}
                label={type.tag ?? undefined} disabled={writesBlocked} onClick={() => setCatalogType(type.type)} />)}
              <MenuDivider />
              <MenuItem icon={<AppIcon name="plus" size={15} />} text={t("Custom provider…")} disabled={writesBlocked} onClick={() => choose(newProvider)} />
            </Menu>}>
              <Button intent="primary" icon={<AppIcon name="plus" size={15} />} endIcon={<AppIcon name="chevronDown" size={14} />} disabled={writesBlocked} aria-haspopup="menu">{t("Add provider")}</Button>
            </PopoverNext>
          : <Button intent="primary" icon={<AppIcon name="plus" size={15} />} disabled={!listing || writesBlocked} onClick={() => choose(newProvider)}>{t("Add provider")}</Button>}
      </div>
    </header>
    {notice && <Callout intent={notice.intent} compact role={notice.intent === "success" ? "status" : "alert"}>
      {t(notice.key, notice.parameters)}{diagnostic && <div className="config-editor-diagnostic">{diagnostic}</div>}</Callout>}
    {/* The providers a newer version wrote: not listed and not saved over, so that they are not taken as lost. */}
    {listing && listing.unsupported.length > 0 && <Callout intent="warning" compact role="status" className="provider-settings-unsupported">
      {t("This version of CodeAlta does not know these providers. They are left out here and kept in the configuration file; a newer version of CodeAlta can use them.")}
      <ul>{listing.unsupported.map(provider => <li key={provider.key}><code>{provider.key}</code> — {t("type {type}", { type: provider.type })}</li>)}</ul>
    </Callout>}
    {/* The providers are sections of the configuration file of the user: the page says where that file is. */}
    <SettingsFileLocations files={files} disabled={busy} />
    {!listing ? <NonIdealState icon={loading ? <ActivitySpinner size={28} /> : <AppIcon name="model" size={36} />}
        title={t(loading ? "Loading configured providers." : "Provider configuration unavailable")} />
      : <div className="provider-settings-layout settings-split">
        <div className="provider-settings-column">
        {providers.length > 1 && <div data-setting="providers.enabled_first" style={{ alignSelf: "flex-end" }}><Switch className="provider-settings-order" checked={listPreferences.enabledFirst} label={t("Enabled providers first")}
          onChange={event => { const enabledFirst = event.currentTarget.checked; changeList(current => ({ ...current, enabledFirst })); }} /></div>}
        <CardList compact className="provider-settings-list settings-split-list" aria-label={t("Configured providers")} data-setting="providers.list">
          {groups.map(group => <Fragment key={group.kind}>
          {/* A title only where there is more than one group: a list of enabled providers alone needs none. */}
          {groups.length > 1 && <div className="provider-settings-group" role="presentation">{group.kind === "favorites" && <AppIcon name="star" size={11} />}<span>{t(groupTitles[group.kind])}</span></div>}
          {group.providers.map(provider => { const state = status(provider.key, provider.enabled); const favorite = isFavoriteProvider(listPreferences, provider.key);
            const rowUpdate = providerRowUpdate(provider, pluginTypes, getPluginUpdate(provider.key), claudeCliState.status, claudeCliState.install);
            const rowBadge = rowUpdate ? providerRowUpdateBadge(rowUpdate, t, locale) : null;
            return <Card key={provider.key} interactive selected={selected === provider.key}
            data-provider-key={provider.key} aria-current={selected === provider.key ? "true" : undefined} onClick={() => choose(provider.key)}>
            <span className="provider-settings-logo"><ProviderIcon providerKey={provider.key} size={20} fallback="model"
              known={{ type: provider.type, name: provider.effectiveName, apiUrl: provider.effectiveApiUrl, icon: provider.icon, color: provider.color, iconData: provider.plugin?.iconData }} /></span>
            <button type="button" className="provider-settings-name settings-own-button" disabled={busy} aria-current={selected === provider.key || undefined}
              aria-label={[provider.effectiveName, provider.key, provider.type, state.label, rowBadge?.title].filter(Boolean).join(", ")}>
              <strong>{provider.effectiveName}</strong><small>{provider.key} · {provider.type}</small></button>
            <span className="provider-settings-tags">{provider.key === (listing.startingProvider ?? listing.defaultProvider) && <Tag minimal round intent="primary" title={t("New sessions start with this provider.")}>{t("Default")}</Tag>}
              {provider.plugin?.tag && <Tag minimal round className="provider-plugin-tag">{provider.plugin.tag}</Tag>}
              <Tag minimal round intent={state.intent}>{state.label}</Tag>
              {rowBadge && <Tag minimal round intent="primary" className="provider-settings-update-tag" data-provider-update={rowBadge.phase}
                icon={rowBadge.phase === "available" ? <AppIcon name="download" size={11} /> : <ActivitySpinner size={11} />}
                title={rowBadge.title} aria-label={rowBadge.title}>{rowBadge.label}</Tag>}</span>
            {/* A favorite is a preference of this window: it saves nothing, so it is never blocked by a save. */}
            <Button variant="minimal" size="small" className="provider-settings-favorite" data-on={favorite} aria-pressed={favorite} icon={<AppIcon name="star" size={14} />}
              aria-label={t(favorite ? "Remove {name} from favorites" : "Add {name} to favorites", { name: provider.effectiveName })}
              title={t(favorite ? "Remove from favorites" : "Add to favorites")}
              onClick={event => { event.stopPropagation(); changeList(current => setFavoriteProvider(current, provider.key, !favorite)); }} />
            {/* The spaces go on a row of their own: however many there are, they never take the room of the name. */}
            {spaceScope && <span className="provider-settings-spaces">
              <ResourceSpaceChip scope={spaceScope} kind="provider" resourceKey={provider.key} name={provider.effectiveName} disabled={busy} /></span>}
          </Card>; })}</Fragment>)}
          {selected === newProvider && <Card interactive selected><span className="provider-settings-logo">{shownLogo && <Logo brand={shownLogo} size={20} fallback="model" />}</span><span className="provider-settings-name"><strong>{form?.displayName || t("New provider")}</strong>
            <small>{form?.key || "…"} · {form?.type}</small></span><Tag minimal round intent="warning">{t("Unsaved changes")}</Tag></Card>}
          {providers.length === 0 && selected !== newProvider && <Card><span className="bp6-text-muted">{t("No providers are configured yet.")}</span></Card>}
        </CardList>
        </div>
        {form && <Section className="provider-settings-form settings-split-detail" icon={shownLogo ? <Logo brand={shownLogo} size={20} fallback="model" /> : undefined} title={original ? original.effectiveName : t("New provider")}
          subtitle={original ? `${original.key} · ${original.type}` : t("Not saved yet")}
          rightElement={<>
            {/* What the provider is doing, beside its name: the same words as on its row. */}
            {original && <Tag minimal round className="provider-settings-state" intent={status(original.key, original.enabled).intent}>{status(original.key, original.enabled).label}</Tag>}
            <Switch checked={form.enabled} disabled={busy} label={t("Enabled")} alignIndicator="end"
              onChange={event => edit({ enabled: event.currentTarget.checked, makeDefault: event.currentTarget.checked && form.makeDefault })} /></>}>
          {stateProblem && !notice && <Callout intent={stateProblem.intent} compact className="provider-state-problem" role="status"
            icon={<AppIcon name={stateProblem.signIn ? "user" : "error"} size={16} />}>{t(stateProblem.key, { provider: original!.effectiveName })}</Callout>}
          {/* Every panel stays mounted: a sign-in that runs in one goes on while another is shown. */}
          <Tabs id="provider-form-tabs" className="provider-form-tabs" selectedTabId={tab} animate={false} onChange={next => setTab(next as ProviderFormTab)}>
            {/* What most people set: the name, the account or the connection, the usage, and what a new session starts with. */}
            <Tab id="general" title={tabTitle("general", "provider", "General")} panelClassName="provider-form-panel" panel={<>
              <FormSection icon="provider" title={t("Provider")}>
                <FormGroup label={t("Display name")} labelFor="provider-name">
                  <DefaultedInput id="provider-name" value={form.displayName} fallback={fallback("displayName") ?? (form.key.trim() || null)} disabled={busy} onChange={displayName => edit({ displayName })} /></FormGroup>
                {/* Said only when it matters: once the key of a saved provider is changed. */}
                <FormGroup label={t("Provider key")} labelFor="provider-key"
                  helperText={original && form.key.trim().toLowerCase() !== original.key.toLowerCase() ? t("Sessions refer to a provider by its key; renaming it does not update them.") : undefined}>
                  <InputGroup id="provider-key" value={form.key} disabled={busy} maxLength={64} spellCheck={false} onChange={event => edit({ key: event.target.value })} placeholder="my-provider" /></FormGroup>
                <FormGroup label={t("Adapter type")} labelFor="provider-type">
                  <HTMLSelect id="provider-type" fill value={form.type} disabled={busy} onChange={event => edit({ type: event.target.value })}
                    options={[...new Set([form.type, ...listing.providerTypes])]} /></FormGroup>
              </FormSection>
              {formPlugin
                ? <>
                  {original && original.type === form.type
                    && <PluginProviderPanel key={`${epoch}:${original.key}:plugin`} epoch={epoch} providerKey={original.key} api={plugins} updateStore={effectiveUpdateStore} refreshToken={reloadCheckToken}
                        hasAccount={formPlugin.hasAccount} capabilities={availability.get(original.key.toLowerCase())?.capabilities ?? null} signedOut={!!signedOut}
                        blocked={dirty ? t("Save before signing in.") : updatingAll ? t("Updating…") : null} runInTerminal={runInTerminal}
                        onChanged={effectiveUpdateStore ? undefined : pluginChanged}
                        // Signed in: the test shows its state, and the rest of the window (new sessions, the tiers) reads the providers again.
                        onSignedIn={() => void test().finally(() => onApplied?.())} />}
                  {pluginSettingsOf(formPlugin, "main").length > 0 && <FormSection icon="terminal" title={t("Agent")}>
                    <PluginProviderFields key={`${original?.key ?? "new"}:${form.type}`} epoch={epoch} type={formPlugin} part="main" values={form.plugin} disabled={busy} onChange={plugin => edit({ plugin })} />
                  </FormSection>}
                  {!(original && original.type === form.type) && <Callout compact icon={<AppIcon name="plugin" size={16} />}>{t("Save the provider, then sign in and test it here.")}</Callout>}
                </>
                : runsOwnCli(form.type)
                ? <div data-setting="providers.account"><ClaudeCodeCli epoch={epoch} api={cliApi} shared={claudeCliState} updateBlocked={!!updatingAll} providerKey={original?.type === form.type ? original.key : null} configDir={form.configDir}
                    command={original?.type === form.type ? original.command : null} /></div>
                : usesAccountSignIn(form.type)
                ? original && original.type === form.type
                  ? <div data-setting="providers.account"><ProviderAccount epoch={epoch} providerKey={original.key} api={login} blocked={dirty ? "Save before signing in." : updatingAll ? "Updating…" : null}
                    onChanged={() => { selectAfterLoad.current = original.key; setGeneration(value => value + 1); onApplied?.(); }} /></div>
                  : <Callout compact icon={<AppIcon name="user" size={16} />} data-setting="providers.account">{t("This provider signs in with its account. Save it, then sign in here.")}</Callout>
                : <FormSection icon="globe" title={t("Connection")} setting="providers.connection">
                  {/* An address is long: it has a line of its own. */}
                  <FormGroup label={t("API URL")} labelFor="provider-url" className="provider-settings-wide">
                    <DefaultedInput id="provider-url" icon="globe" value={form.apiUrl} fallback={fallback("apiUrl") ?? original?.effectiveApiUrl ?? null} disabled={busy} onChange={apiUrl => edit({ apiUrl })} /></FormGroup>
                  <FormGroup label={t("API key environment variable")} labelFor="provider-key-env" helperText={t("Preferred: the key stays out of the configuration file.")}>
                    <DefaultedInput id="provider-key-env" icon="terminal" value={form.apiKeyEnv} fallback={fallback("apiKeyEnv")} disabled={busy} onChange={apiKeyEnv => edit({ apiKeyEnv })} /></FormGroup>
                  {/* A key typed here goes into the file; one kept as a secret is named under the fields. */}
                  <FormGroup label={t("API key")} labelFor="provider-secret" helperText={original?.hasApiKey ? t("A key is stored in the configuration file. Leave blank to keep it.")
                    : original?.apiKeySecret ? undefined : t("Stored as plain text in the configuration file.")}>
                    <InputGroup id="provider-secret" type="password" autoComplete="off" value={form.apiKey} disabled={busy || form.clearApiKey}
                      leftElement={<span className="provider-input-icon"><AppIcon name="secret" size={14} /></span>}
                      onChange={event => edit({ apiKey: event.target.value })} placeholder={original?.hasApiKey ? "••••••••" : ""} />
                    {original?.hasApiKey && <Checkbox checked={form.clearApiKey} disabled={busy} label={t("Remove the stored key")}
                      onChange={event => edit({ clearApiKey: event.currentTarget.checked, apiKey: "" })} />}</FormGroup>
                  {!original && <p className="provider-settings-wide provider-form-note"><AppIcon name="secret" size={13} /> {t("Once the provider is saved, its key can be kept as a secret or taken from a vault here.")}</p>}
                  {original && original.type === form.type && <div className="provider-key-sources">
                    <ProviderKeySecret key={original.key} provider={original} disabled={writesBlocked || dirty}
                      onKeep={name => void settle(() => secretKeys.keepKeyAsSecret({ expectedEpoch: epoch, expectedRevision: listing!.revision, key: original.key, secretName: name },
                        { timeoutMilliseconds: 60000 }), original.key)} />
                    <ProviderKeyVault key={`${original.key}:vault`} epoch={epoch} provider={original} disabled={writesBlocked || dirty}
                      onUse={name => settle(() => secretKeys.useSecretForKey({ expectedEpoch: epoch, expectedRevision: listing!.revision, key: original.key, secretName: name },
                        { timeoutMilliseconds: 60000 }), original.key)} /></div>}
                </FormSection>}
              {original && original.type === form.type && (hasSubscriptionUsage(form.type) || mayHaveSubscriptionUsage(form.type))
                && <div data-setting="providers.usage"><ProviderUsagePanel key={`${original.key}:usage`} epoch={epoch} providerKey={original.key} api={usage} whenSupported={mayHaveSubscriptionUsage(form.type)} codexPairing={codexUsagePairing} /></div>}
              {/* The organization of a Copilot account can set a policy that every session follows. */}
              {original && original.type === form.type && (form.type === "copilot" || form.type === "copilot-sdk") && <div data-setting="providers.organization_policy"><ManagedPolicyPanel key={`${original.key}:policy`} providerKey={original.key} epoch={epoch} api={policy} /></div>}
              <FormSection icon="newSession" title={t("New sessions")} setting="providers.new_sessions">
                <FormGroup label={t("Default model")} labelFor="provider-model">
                  <div className="provider-model-field">
                    <DefaultedInput id="provider-model" value={form.model} fallback={fallback("model")} unset={t("First model listed")} disabled={busy} onChange={model => edit({ model })} />
                    <ProviderModelPicker key={`${epoch}:${modelProvider}:${listing.revision}`} epoch={epoch} providerId={modelProvider} disabled={busy || probing}
                      value={form.model} fallback={fallback("model")} readModels={readModels} onChange={model => edit({ model })} />
                  </div></FormGroup>
                <FormGroup label={t("Reasoning")} labelFor="provider-reasoning">
                  <HTMLSelect id="provider-reasoning" fill value={form.reasoningEffort} disabled={busy} onChange={event => edit({ reasoningEffort: event.target.value })}>
                    <option value="">{fallback("reasoningEffort") ? t("Default ({value})", { value: fallback("reasoningEffort")! }) : t("High when supported")}</option>
                    {[...new Set([...(form.reasoningEffort ? [form.reasoningEffort] : []),
                      ...listing.reasoningEfforts.filter(effort => effort !== "persistent" || form.type === "codex" || form.type === "codex-cli")])].map(effort => <option key={effort} value={effort}>{effort}</option>)}
                  </HTMLSelect></FormGroup>
                <ProviderContextSize key={`${epoch}:${modelProvider}:${listing.revision}`} epoch={epoch}
                  providerId={modelProvider && availability.get(modelProvider.toLowerCase())?.availability === "Ready" ? modelProvider : null}
                  model={form.model.trim() || fallback("model")} value={form.contextSize} disabled={busy} readModels={readModels} onChange={contextSize => edit({ contextSize })} />
                <Checkbox className="provider-settings-wide" checked={form.makeDefault} disabled={busy || !form.enabled} label={t("Use as the default provider for new sessions")}
                  onChange={event => edit({ makeDefault: event.currentTarget.checked })} />
              </FormSection>
            </>} />
            {/* How the sessions of the provider run: what they may do, how many at once, and where. */}
            <Tab id="sessions" title={tabTitle("sessions", "chat", "Sessions")} panelClassName="provider-form-panel" panel={<>
              {(permissionModes || !original?.modelServer) && <FormSection icon="shield" title={t("Permissions and limits")} setting="providers.sessions">
                {permissionModes && <FormGroup label={t("Permissions")} labelFor="provider-permission-mode"
                  helperText={runsOwnCli(form.type) ? t("The mode the CLI starts a session in. What the mode does not decide by itself is asked here.") : undefined}>
                  <HTMLSelect id="provider-permission-mode" fill value={form.permissionMode} disabled={busy} onChange={event => edit({ permissionMode: event.target.value })}>
                    <option value="">{runsOwnCli(form.type) ? t("The setting of the CLI") : "default"}</option>
                    {[...new Set([...(form.permissionMode ? [form.permissionMode] : []), ...permissionModes])].map(mode => <option key={mode} value={mode}>{mode}</option>)}
                  </HTMLSelect></FormGroup>}
                {/* Beyond it, the requests of the sessions wait their turn: a turn, for an agent that runs its own loop. A provider of a
                    model server has none: the slots of its models decide, and their machine holds the queue. */}
                {!original?.modelServer && <FormGroup label={t("Requests at once")} labelFor="provider-max-requests" helperText={t("The most requests this provider gets at once; the sessions beyond it wait their turn.")}>
                  <InputGroup id="provider-max-requests" value={form.maxConcurrentRequests} disabled={busy} inputMode="numeric" spellCheck={false}
                    intent={form.maxConcurrentRequests.trim() && requestLimit(form.maxConcurrentRequests) === null ? "danger" : "none"}
                    placeholder={form.type === "codex" ? "16" : t("No limit")} onChange={event => edit({ maxConcurrentRequests: event.target.value })} /></FormGroup>}
              </FormSection>}
              {/* The sandbox of the sessions of a saved provider, and of some of its models; each choice is saved at once. */}
              {sandbox && original && <FormSection icon="sandbox" title={t("Sandbox")} immediate setting="providers.sandbox">
                <div className="provider-settings-wide"><ProviderSandboxField key={original.key} epoch={epoch} providerKey={original.key} providerName={original.effectiveName} disabled={busy}
                  api={sandbox} readModels={readModels} /></div></FormSection>}
              {/* The mode of Code Mode of a saved provider, and of some of its models; each choice is saved at once. */}
              {codeMode && original && <FormSection icon="code" title={t("Code Mode")} immediate setting="providers.code_mode">
                <div className="provider-settings-wide"><ProviderCodeModeField key={original.key} epoch={epoch} providerKey={original.key} providerName={original.effectiveName} disabled={busy}
                  api={codeMode} readModels={readModels} /></div></FormSection>}
              {/* A provider is assigned to spaces once it is saved; each click of the chip saves at once. */}
              {spaceScope && original && <FormSection icon="space" title={t("Spaces")} immediate>
                <div className="provider-settings-wide"><ResourceSpaceChip scope={spaceScope} kind="provider" resourceKey={original.key} name={original.effectiveName} disabled={busy} /></div></FormSection>}
              {!original && (sandbox || codeMode || spaceScope) && <p className="provider-form-note">{t("Save the provider to choose its sandbox, its Code Mode and its spaces.")}</p>}
            </>} />
            {/* The models the provider lists: their order, and the ones it hides. */}
            <Tab id="models" title={tabTitle("models", "model", "Models")} panelClassName="provider-form-panel" panel={<>
              <FormSection icon="list" title={t("Model list")} setting="providers.model_order">
                {/* Blank is the order of the type: the agents of a plugin may sort their models by default. */}
                <FormGroup label={t("Model order")} labelFor="provider-models-order">
                  <HTMLSelect id="provider-models-order" fill value={form.modelsOrder} disabled={busy} onChange={event => edit({ modelsOrder: event.target.value })}>
                    <option value="">{t("Default ({value})", { value: modelsOrderLabel(formPlugin?.modelsOrder ?? "provider", t) })}</option>
                    {[...new Set([...modelsOrders, ...(form.modelsOrder ? [form.modelsOrder] : [])])].map(order => <option key={order} value={order}>{modelsOrderLabel(order, t)}</option>)}
                  </HTMLSelect></FormGroup>
                <div className="provider-form-action"><Button icon={<AppIcon name="model" size={15} />} onClick={onOpenModels}>{t("Browse models")}</Button></div>
              </FormSection>
              {/* The keys of the children of this panel are distinct: React leaves behind a copy of a child whose key another one has. */}
              <div data-setting="providers.hidden_models"><ProviderModelVisibility key={`${original?.key ?? newProvider}:visibility`} epoch={epoch} revision={listing.revision}
                providerId={modelProvider && availability.get(modelProvider.toLowerCase())?.availability === "Ready" ? modelProvider : null}
                hide={form.modelsHide} show={form.modelsShow} disabled={busy} readModels={readModels} onChange={change => edit(change)} /></div>
            </>} />
            {/* What few people change: how the provider looks, what its program starts with, and the configuration file. */}
            <Tab id="advanced" title={tabTitle("advanced", "settings", "Advanced")} panelClassName="provider-form-panel" panel={<>
              <FormSection icon="palette" title={t("Appearance")} setting="providers.appearance">
                <FormGroup label={t("Icon")} labelFor="provider-icon">
                  <ProviderIconPicker id="provider-icon" value={form.icon} automatic={automaticLogo!} shown={shownLogo!} disabled={busy} onChange={icon => edit({ icon })} /></FormGroup>
                <FormGroup label={t("Icon color")} labelFor="provider-color">
                  <ProviderColorInput id="provider-color" value={form.color} disabled={busy} onChange={color => edit({ color })} /></FormGroup>
              </FormSection>
              {runsOwnCli(form.type) && <FormSection icon="terminal" title={t("Claude Code CLI")} setting="providers.claude_cli">
                <FormGroup label={t("Account folder")} labelFor="provider-config-dir"
                  helperText={t("The folder of the Claude account of this provider (CLAUDE_CONFIG_DIR). A new folder starts without settings, memory or MCP servers.")}>
                  <InputGroup id="provider-config-dir" value={form.configDir} disabled={busy} spellCheck={false} placeholder={t("~/.claude, the folder of Claude Code")}
                    onChange={event => edit({ configDir: event.target.value })} /></FormGroup>
                <FormGroup label="ANTHROPIC_API_KEY" labelFor="provider-anthropic-key"
                  helperText={t("When this variable is set. Without an answer saved by Claude Code, sessions do not start.")}>
                  <HTMLSelect id="provider-anthropic-key" fill value={form.anthropicApiKey} disabled={busy} onChange={event => edit({ anthropicApiKey: event.target.value })}>
                    <option value="">{t("Follow the answer saved by Claude Code")}</option>
                    <option value="ignore">{t("Ignore it: use my Claude login")}</option>
                    <option value="use">{t("Use it: bill its API account")}</option>
                  </HTMLSelect></FormGroup>
                <FormGroup label={t("Environment")} className="provider-settings-wide"
                  helperText={t("Variables the CLI of this provider starts with. In a sandbox on macOS, a token of its account (CLAUDE_CODE_OAUTH_TOKEN, made with claude setup-token) signs it in: keep it as a secret, with the key button of its row.")}>
                  <ProviderEnvironment id="provider-environment" epoch={epoch} value={form.environment} disabled={busy} namePlaceholder="CLAUDE_CODE_OAUTH_TOKEN"
                    onChange={environment => edit({ environment })} /></FormGroup>
                {/* Who loads the instruction files of Claude Code, and who keeps its memory: CodeAlta or the CLI, never both. */}
                <div className="provider-settings-wide provider-claude-ownership" data-setting="providers.claude_cli">
                  <FormGroup helperText={t(form.disableClaudeMds
                    ? "CodeAlta reads CLAUDE.md, CLAUDE.local.md and .claude/rules and gives them to the session with the other instructions of the project, as it does for every provider. The CLI is told not to load them."
                    : "The CLI loads CLAUDE.md, CLAUDE.local.md and .claude/rules itself, and CodeAlta leaves them out of what it sends, so they are read once. CodeAlta still gives AGENTS.md and .alta/rules.")}>
                    <Switch id="provider-disable-claude-mds" checked={form.disableClaudeMds} disabled={busy} label={t("CodeAlta loads the CLAUDE.md files")}
                      onChange={event => edit({ disableClaudeMds: event.currentTarget.checked })} /></FormGroup>
                  <FormGroup helperText={t(form.useNativeMemory
                    ? "The CLI keeps its own auto-memory in the folder of its account, beside the memory of CodeAlta. What it remembers there is not shown in Settings > Memory and is not given to other providers."
                    : "The memory of CodeAlta (Settings > Memory) is the memory of these sessions, shared with every provider. The auto-memory of the CLI is turned off while CodeAlta's is on.")}>
                    <Switch id="provider-use-native-memory" checked={form.useNativeMemory} disabled={busy} label={t("Keep the auto-memory of Claude Code")}
                      onChange={event => edit({ useNativeMemory: event.currentTarget.checked })} /></FormGroup>
                </div>
              </FormSection>}
              {formPlugin && pluginSettingsOf(formPlugin, "advanced").length > 0 && <FormSection icon="terminal" title={formPlugin.name}
                setting={form.type === "codex-cli" ? "providers.codex_cli" : form.type === "acp" ? "providers.acp_agent" : undefined}>
                <PluginProviderFields key={`${original?.key ?? "new"}:${form.type}`} epoch={epoch} type={formPlugin} part="advanced" values={form.plugin} disabled={busy} onChange={plugin => edit({ plugin })} />
              </FormSection>}
              <FormSection icon="config" title={t("Configuration file")}>
                <div className="provider-settings-wide provider-form-file"><span>{t("Every other provider setting is in the configuration file.")}</span>
                  <Button icon={<AppIcon name="edit" size={15} />} onClick={onOpenConfiguration}>{t("Open the configuration file")}</Button></div>
              </FormSection>
            </>} />
          </Tabs>
          <SectionCard className="provider-settings-footer settings-split-footer">
            {problem && dirty && <span className="provider-settings-problem" role="alert">{t(problem)}</span>}
            {movedSessions > 0
              // Their transcripts stay in the old folder: the CLI started with the new one does not find them.
              ? <PopoverNext isOpen={confirmFolder} placement="top-start" onClose={() => setConfirmFolder(false)} content={<div className="provider-settings-confirm">
                  <p>{movedSessions === 1 ? t("1 session uses this provider. Its conversation stays in the old folder, where Claude Code will no longer find it.")
                    : t("{count} sessions use this provider. Their conversations stay in the old folder, where Claude Code will no longer find them.", { count: String(movedSessions) })}</p>
                  <Button intent="primary" disabled={writesBlocked} onClick={save}>{t("Change the folder")}</Button></div>}>
                  <Button intent="primary" disabled={!dirty || !!problem || writesBlocked} onClick={() => setConfirmFolder(true)}>{t("Save and apply")}</Button>
                </PopoverNext>
              : <Button intent="primary" disabled={!dirty || !!problem || writesBlocked} onClick={save}>{t("Save and apply")}</Button>}
            <Button disabled={!dirty || busy} onClick={() => { if (baseline) setForm(baseline); }}>{t("Revert")}</Button>
            <span className="provider-settings-spacer" />
            {original && <Button icon={probing ? <ActivitySpinner size={14} /> : <AppIcon name="check" size={15} />} disabled={!original.enabled || probing || writesBlocked || dirty}
              title={dirty ? t("Save before testing.") : undefined} onClick={() => void test()}>{t(probing ? "Testing selected provider…" : "Test selected provider")}</Button>}
            {original && <Button variant="minimal" icon={<AppIcon name="duplicate" size={15} />} disabled={writesBlocked || dirty}
              title={t(dirty ? "Save before duplicating." : "Another account of the same type: a copy of this provider with a folder of its own.")} onClick={duplicate}>{t("Duplicate")}</Button>}
            {/* The question is of one provider: it closes once answered, and when another provider is selected. */}
            {original && <PopoverNext placement="top-end" isOpen={confirmRemove} onInteraction={setConfirmRemove} content={<div className="provider-settings-confirm"><p>{t("Remove {name} from the configuration? Sessions that use it keep their history.", { name: original.effectiveName })}</p>
              <Button intent="danger" disabled={writesBlocked} onClick={remove}>{t("Remove provider")}</Button></div>}>
              <Button variant="minimal" intent="danger" icon={<AppIcon name="trash" size={15} />} disabled={writesBlocked} aria-label={t("Remove provider")} title={t("Remove provider")} />
            </PopoverNext>}
          </SectionCard>
        </Section>}
      </div>}
    {tourSteps.length > 0 && <GuidedTour steps={tourSteps} label={t("Setup guide")} onClose={closeTour} />}
    {catalogType && <ProviderCatalogDialog epoch={epoch} type={catalogType} api={plugins}
      title={catalogs.find(type => type.type === catalogType)?.catalogTitle ?? catalogType}
      onAdded={key => { selectAfterLoad.current = key; setGeneration(value => value + 1); onApplied?.(); }}
      onOpen={key => { setCatalogType(null); choose(key); }}
      onClose={() => setCatalogType(null)} />}
  </main>;
}
