import { useCallback, useEffect, useId, useRef, useState } from "react";
import { Button, PopoverNext, Switch, Tag, type MiddlewareConfig } from "@blueprintjs/core";
import { modelCatalog, providerUsage, type ModelCatalogProvidersResponse } from "#neoastra";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon } from "../AppIcon";
import { ProviderIcon, useProviderName } from "../ProviderIcon";
import { useProviderListPreferences } from "../providerListOrder";
import { useShellLanguage } from "../shellLanguage";
import { formatLocale } from "../localization";
import { UsageLimitList, usageNote, useProviderUsage } from "../UsageLimits";
import { limitIntent, limitLabel, planLabel, providerLimits, resetMoment, timeLeft, type UsageLimit } from "../subscriptionUsage";
import { gaugeLimits, gaugeWindowLabel, visibleUsageProviders, type UsageProvider } from "./providerUsage";

type UsageRead = ReturnType<typeof useProviderUsage>;
type Api = Pick<typeof providerUsage, "read">;
type RowState = Readonly<{ loading: boolean; supported: boolean }>;

/** Keeps the panel in the window, and as tall as the room beside its button: a taller one would cover the prompt controls. */
const panelMiddleware: MiddlewareConfig = {
  shift: { padding: 8 },
  size: { padding: 8, apply: ({ availableHeight, elements }) =>
    elements.floating.style.setProperty("--provider-usage-room", `${Math.max(0, Math.floor(availableHeight))}px`) },
};

/** A local draft has no turn limits yet. Use the same provider reading as the session toolbar. */
export function DraftProviderUsage({ epoch, provider, active }: { epoch: string; provider: string; active: boolean }) {
  const selected = useProviderUsage(epoch, provider, active, providerUsage, "meter");
  return <ProviderUsageQuickView epoch={epoch} provider={provider} selected={selected} disabled={!active}
    limits={selected.response?.status === "ok" ? providerLimits(selected.response.limits) : []} />;
}

/**
 * The selected provider's windows, a small bar each as in the panel its button opens: a ring is the context size.
 * Without a window to show, a dashed line stands for the usage, which is not a bar at 0%.
 */
export function ProviderUsageGauge({ provider, limits, now = Date.now() }: { provider: string; limits: readonly UsageLimit[]; now?: number }) {
  const { t, locale } = useShellLanguage();
  const name = useProviderName(provider) ?? provider;
  const windows = gaugeLimits(limits);
  return <span className="provider-usage-gauges">
    <ProviderIcon providerKey={provider} size={14} />
    {windows.map(limit => {
      const { key, scope } = limitLabel(limit);
      const percent = Math.round(limit.usedPercent!);
      const until = timeLeft(limit.resetsAt, now);
      const moment = resetMoment(limit.resetsAt, now, locale);
      const label = [name, t(key), scope, t("{percent}% used", { percent }),
        until && t("Resets in {time}", { time: until }), moment].filter(Boolean).join(" · ");
      return <span key={limit.id} className="provider-usage-gauge" data-intent={limitIntent(percent)}
        role="meter" aria-label={label} aria-valuemin={0} aria-valuemax={100} aria-valuenow={Math.max(0, Math.min(100, percent))} title={label}>
        <span className="provider-usage-period">{t(gaugeWindowLabel(limit))}</span>
        <span className="provider-usage-percent">{percent}%</span>
        <span className="provider-usage-bar"><span style={{ width: `${Math.max(0, Math.min(100, percent))}%` }} /></span>
      </span>;
    })}
    {!windows.length && <span className="provider-usage-gauge-empty">
      <span className="provider-usage-period">{t("Usage")}</span>
      <span className="provider-usage-bar" />
    </span>}
  </span>;
}

export function ProviderUsageQuickView({ epoch, provider, selected, limits, disabled = false, api = providerUsage, catalog = modelCatalog }: {
  epoch: string; provider: string; selected: UsageRead; limits: readonly UsageLimit[]; disabled?: boolean;
  api?: Api; catalog?: Pick<typeof modelCatalog, "providers">;
}) {
  const { t, locale } = useShellLanguage();
  const name = useProviderName(provider) ?? provider;
  const [open, setOpen] = useState(false);
  const trigger = useRef<HTMLButtonElement>(null);
  const id = useId();
  const now = Date.now();
  const summary = gaugeLimits(limits).map(limit => {
    const { key, scope } = limitLabel(limit);
    const until = timeLeft(limit.resetsAt, now);
    return [t(key), scope, t("{percent}% used", { percent: Math.round(limit.usedPercent!) }),
      until && t("Resets in {time}", { time: until }), resetMoment(limit.resetsAt, now, locale)].filter(Boolean).join(" · ");
  });
  const label = [t("Provider usage"), name, ...summary].join("\n");
  useEffect(() => { if (disabled) setOpen(false); }, [disabled]);
  // Refresh temporarily disables its button, which can move focus out of the popover.
  useEffect(() => {
    if (!open) return;
    function escape(event: KeyboardEvent) {
      if (event.key !== "Escape" || event.defaultPrevented) return;
      event.preventDefault();
      event.stopPropagation();
      setOpen(false);
      trigger.current?.focus();
    }
    document.addEventListener("keydown", escape, true);
    return () => document.removeEventListener("keydown", escape, true);
  }, [open]);
  return <PopoverNext isOpen={open && !disabled} disabled={disabled} placement="top-end"
    shouldReturnFocusOnClose
    popoverClassName="provider-usage-popover" middleware={panelMiddleware}
    onInteraction={setOpen} content={open && !disabled ? <ProviderUsageQuickViewPanel key={`${epoch}:${provider}`}
      epoch={epoch} provider={provider} selected={selected} limits={limits} api={api} catalog={catalog} titleId={id} onClose={() => setOpen(false)} /> : undefined}>
    <Button ref={trigger} variant="minimal" className="provider-usage-trigger" disabled={disabled}
      aria-label={label} title={label} aria-haspopup="dialog" aria-expanded={open && !disabled} aria-controls={open ? id : undefined}>
      <ProviderUsageGauge provider={provider} limits={limits} now={now} />
    </Button>
  </PopoverNext>;
}

function ProviderUsageQuickViewPanel({ epoch, provider, selected, limits, api, catalog, titleId, onClose }: {
  epoch: string; provider: string; selected: UsageRead; limits: readonly UsageLimit[]; api: Api;
  catalog: Pick<typeof modelCatalog, "providers">; titleId: string; onClose: () => void;
}) {
  const { t } = useShellLanguage();
  const [{ favorites }] = useProviderListPreferences();
  const [favoritesOnly, setFavoritesOnly] = useState(() => favorites.length > 0);
  const [list, setList] = useState<ModelCatalogProvidersResponse | null>(null);
  const [failed, setFailed] = useState(false);
  const [listRequest, setListRequest] = useState(0);
  const [refreshVersion, setRefreshVersion] = useState(0);
  const [states, setStates] = useState<Record<string, RowState>>({});
  const onState = useCallback((key: string, state: RowState) => {
    setStates(previous => previous[key]?.loading === state.loading && previous[key]?.supported === state.supported
      ? previous : { ...previous, [key]: state });
  }, []);
  useEffect(() => {
    const abort = new AbortController();
    setFailed(false);
    void catalog.providers({ expectedEpoch: epoch }, { signal: abort.signal }).then(value => {
      if (abort.signal.aborted) return;
      if (value.status !== "ok" || value.epoch !== epoch) setFailed(true);
      else setList(value);
    }, () => { if (!abort.signal.aborted) setFailed(true); });
    return () => abort.abort();
  }, [epoch, catalog, listRequest]);
  const visible = visibleUsageProviders(list?.providers ?? [], favorites, favoritesOnly);
  const loading = !failed && (!list || visible.some(value => states[value.id]?.loading !== false));
  const empty = !!list && visible.every(value => states[value.id]?.supported === false);
  // Two columns hold what most people have; a third one is for a list that would scroll in two.
  const shown = visible.filter(value => states[value.id]?.supported !== false).length;
  const columns = shown > 6 ? 3 : shown > 1 ? 2 : 1;
  function refresh() {
    if (!list) { setListRequest(value => value + 1); return; }
    setRefreshVersion(value => value + 1);
    if (visible.some(value => value.id.toLowerCase() === provider.toLowerCase() && states[value.id]?.supported !== false)) selected.refresh();
  }
  return <section id={titleId} className="provider-usage-quick-view" data-columns={columns} role="dialog" aria-labelledby={`${titleId}-title`} onKeyDown={event => {
    // Never let Enter or prompt shortcuts submit a draft.
    if (event.key !== "Escape" && event.key !== "Tab") event.stopPropagation();
  }}>
    <header>
      <strong id={`${titleId}-title`}>{t("Provider usage")}</strong>
      <Switch checked={favoritesOnly} label={t("Favorites")} onChange={event => setFavoritesOnly(event.currentTarget.checked)} />
      <Button variant="minimal" size="small" icon={<AppIcon name="refresh" size={14} />} onClick={refresh}
        disabled={loading} aria-label={t("Refresh usage")} title={t("Refresh usage")} />
      <Button variant="minimal" size="small" icon={<AppIcon name="close" size={14} />} onClick={onClose} aria-label={t("Close")} title={t("Close")} />
    </header>
    <div className="provider-usage-entries" aria-busy={loading}>
      {!list && !failed && <p role="status">{t("Reading the usage…")}</p>}
      {failed && <p role="status">{t("The provider list could not be read.")}</p>}
      <div className="provider-usage-columns">
        {visible.map(value => <ProviderUsageQuickViewRow key={value.id} epoch={epoch} provider={value} api={api}
          selected={value.id.toLowerCase() === provider.toLowerCase() ? selected : undefined}
          limits={value.id.toLowerCase() === provider.toLowerCase() ? limits : undefined} refreshVersion={refreshVersion} onState={onState} />)}
      </div>
      {empty && <p role="status">{t("No providers in this view report usage.")}</p>}
      {list?.truncated && <p>{t("More entries are not shown.")}</p>}
    </div>
  </section>;
}

function ProviderUsageQuickViewRow({ epoch, provider, selected, limits, api, refreshVersion, onState }: {
  epoch: string; provider: UsageProvider; selected?: UsageRead; limits?: readonly UsageLimit[]; api: Api; refreshVersion: number;
  onState: (key: string, state: RowState) => void;
}) {
  const own = useProviderUsage(epoch, provider.id, !selected, api);
  const read = selected ?? own;
  const version = useRef(refreshVersion);
  useEffect(() => { if (selected) selected.reread(); }, [selected?.reread]);
  useEffect(() => {
    if (version.current === refreshVersion) return;
    version.current = refreshVersion;
    if (!selected && own.response?.supported !== false) own.refresh();
  }, [refreshVersion, selected, own.refresh]);
  const supported = read.response?.supported !== false;
  const loading = !read.response || read.loading;
  useEffect(() => { onState(provider.id, { loading, supported }); }, [provider.id, loading, supported, onState]);
  return <ProviderUsageQuickViewEntry provider={provider} read={read} limits={limits} />;
}

/** Shared limit meters and status messages, without another refresh button per provider. */
export function ProviderUsageQuickViewEntry({ provider, read, limits }: {
  provider: UsageProvider; read: Pick<UsageRead, "response" | "loading">; limits?: readonly UsageLimit[];
}) {
  const { t, locale } = useShellLanguage();
  if (read.response?.supported === false) return null;
  const shown = limits ?? (read.response?.status === "ok" ? providerLimits(read.response.limits) : []);
  const note = usageNote(read.response);
  const plan = planLabel(read.response?.plan);
  const observed = read.response?.observedAt && !Number.isNaN(Date.parse(read.response.observedAt))
    ? new Date(read.response.observedAt).toLocaleTimeString(formatLocale(locale), { hour: "2-digit", minute: "2-digit" }) : null;
  return <section className="provider-usage-entry" aria-label={provider.name} aria-busy={read.loading}>
    <header>
      <strong className="with-logo"><ProviderIcon providerKey={provider.id} />{provider.name}</strong>
      {plan && <Tag minimal round>{plan}</Tag>}
      {read.loading ? <ActivitySpinner size={14} /> : observed && <small>{t("updated {time}", { time: observed })}</small>}
    </header>
    {shown.length > 0 && <UsageLimitList limits={shown} />}
    {note && <p role="status">{t(note.key, note.tool ? { tool: note.tool } : undefined)}</p>}
    {!shown.length && !note && <p role="status">{t(read.loading || !read.response ? "Reading the usage…" : "No usage is reported for this account.")}</p>}
  </section>;
}
