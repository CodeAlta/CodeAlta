import { useCallback, useEffect, useRef, useState } from "react";
import { Button, HTMLSelect, Tag } from "@blueprintjs/core";
import { providerUsage, type ProviderUsageResponse } from "#neoastra";
import { ActivitySpinner } from "./ActivitySpinner";
import { AppIcon } from "./AppIcon";
import { PaintedProgressBar } from "./PaintedProgressBar";
import type { MessageKey } from "./localization";
import { formatLocale } from "./localization";
import { downloadSize } from "./pluginProviders/pluginProviderForm";
import { useShellLanguage } from "./shellLanguage";
import { elapsedPercent, limitAmount, limitIntent, limitLabel, planLabel, providerLimits, resetMoment, timeLeft, type UsageLimit } from "./subscriptionUsage";

type Api = Pick<typeof providerUsage, "read">;
const units: Record<string, MessageKey> = { requests: "requests", credits: "credits" };

/** A configured `codex-cli` provider that a direct `codex` provider can reuse for subscription usage. */
export type CodexCliCandidate = Readonly<{ key: string; name: string; enabled: boolean }>;

/** Live download progress when adding Codex CLI directly from the Usage panel. */
export type CodexInstallProgress = Readonly<{ message: string | null; received: number | null; total: number | null }>;

/** Guided pairing controls for a direct `codex` provider whose usage is read through Codex CLI. */
export type CodexUsagePairing = Readonly<{
  /** The configured `codex_cli_provider` key on this provider, or null for automatic matching. */
  linkedProvider: string | null;
  /** Configured `codex-cli` providers available to reuse for usage. */
  cliProviders: readonly CodexCliCandidate[];
  /** Whether the `codex-cli` catalog is available to download and add a new Codex CLI provider. */
  canAddCliProvider: boolean;
  /** Whether config edits or installs are currently disabled. */
  disabled?: boolean;
  /** Saves `codex_cli_provider` on this provider (null clears back to automatic matching). */
  onLink: (cliProviderKey: string | null) => Promise<boolean>;
  /** Switches to a `codex-cli` provider in Settings so the user can sign in there. */
  onOpenProvider: (cliProviderKey: string) => void;
  /** Downloads the pinned Codex CLI if needed, adds a `codex-cli` provider, pairs it, and opens it. */
  onAddCliProvider: (onProgress: (progress: CodexInstallProgress) => void) => Promise<string | null>;
}>;

function codexKeySuffix(key: string, prefix: string): string | null {
  const lower = key.trim().toLowerCase();
  if (lower === prefix) return "";
  if (lower.startsWith(`${prefix}-`) || lower.startsWith(`${prefix}_`)) return lower.slice(prefix.length + 1);
  return null;
}

/**
 * Picks the best `codex-cli` provider to open for a direct `codex` provider: the explicitly paired one, else the one
 * that answered, else the one whose key suffix matches (`codex-business` -> `codex-cli-business`), else the first enabled one.
 */
export function suggestedCodexCliProvider(
  directKey: string,
  linkedProvider: string | null,
  sourceProviderKey: string | null | undefined,
  cliProviders: readonly CodexCliCandidate[],
): CodexCliCandidate | null {
  if (cliProviders.length === 0) return null;
  const byKey = (key: string | null | undefined) => key ? cliProviders.find(item => item.key.toLowerCase() === key.toLowerCase()) ?? null : null;
  const direct = byKey(linkedProvider) ?? byKey(sourceProviderKey);
  if (direct) return direct;
  const suffix = codexKeySuffix(directKey, "codex");
  if (suffix !== null) {
    const matched = cliProviders.find(item => codexKeySuffix(item.key, "codex-cli") === suffix);
    if (matched) return matched;
  }
  return cliProviders.find(item => item.enabled) ?? cliProviders[0];
}

/**
 * The limits of a subscription, one meter each: how much is used, how far the period has gone (the mark on the
 * meter), what is counted or spent when the provider says it, and when the limit starts over.
 */
export function UsageLimitList({ limits, now = Date.now() }: { limits: readonly UsageLimit[]; now?: number }) {
  const { t, locale } = useShellLanguage();
  return <div className="subscription-limits">{limits.map(limit => {
    const { key, scope } = limitLabel(limit);
    const percent = limit.usedPercent === null ? null : Math.round(limit.usedPercent);
    const elapsed = elapsedPercent(limit, now);
    const until = timeLeft(limit.resetsAt, now);
    const moment = until ? resetMoment(limit.resetsAt, now, locale) : null;
    const unit = limit.unit && units[limit.unit] ? t(units[limit.unit]) : limit.unit ?? "";
    const amount = (value: number) => limitAmount(value, limit.currency, locale);
    const counted = limit.used !== null && limit.total !== null
      ? t("{used} of {total} {unit}", { used: amount(limit.used), total: amount(limit.total), unit }).replace(/\s+/g, " ").trim() : null;
    // Money spent without a limit to be a share of: the amount is its figure.
    const spent = limit.used !== null && limit.total === null && limit.currency ? t("{amount} spent", { amount: amount(limit.used) }) : null;
    // A balance has no total to be a share of: what is left is its figure.
    const left = limit.remaining !== null
      ? t("{count} {unit} left", { count: amount(limit.remaining), unit: limit.id === "credits" ? "" : unit }).replace(/\s+/g, " ").trim() : null;
    const headline = limit.unlimited ? t("Unlimited") : percent !== null ? t("{percent}% used", { percent }) : spent ?? left;
    return <div key={limit.id} className="subscription-limit" data-intent={limit.unlimited ? "none" : limitIntent(percent)}>
      <div className="subscription-limit-head">
        <span className="subscription-limit-name">{t(key)}{scope && <small>{scope}</small>}</span>
        {headline && <strong>{headline}</strong>}
      </div>
      {!limit.unlimited && percent !== null && <div className="subscription-limit-bar" role="meter" aria-valuemin={0} aria-valuemax={100}
        aria-valuenow={Math.min(100, percent)} aria-label={`${t(key)}${scope ? ` ${scope}` : ""}`}>
        <span style={{ width: `${Math.min(100, percent)}%` }} />
        {elapsed !== null && <i style={{ left: `${elapsed}%` }} title={t("Time elapsed in this period: {percent}%", { percent: Math.round(elapsed) })} />}
      </div>}
      {(counted || until) && <div className="subscription-limit-foot">
        <span>{counted}</span>
        {until && <span>{t("Resets in {time}", { time: until })}{moment && <small>{moment}</small>}</span>}
      </div>}
    </div>;
  })}</div>;
}

// The host shares the same cooldown across all toolbar meters of a provider (ProviderUsageService.MeterFreshness).
const meterInterval = 150_000;

/**
 * Reads the usage of a provider when asked: on the first render that is `active`, on `reread` (using the host cache),
 * and on `refresh` (asking the provider again). A host that does not answer leaves the provider as one that has a
 * usage, unless this is a probe. A toolbar meter never triggers a first-time tool install on its own.
 */
export function useProviderUsage(epoch: string | null, providerKey: string | null, active: boolean, api: Api = providerUsage, mode: "meter" | "panel" | "probe" = "panel") {
  const [answer, setAnswer] = useState<{ epoch: string; providerKey: string; response: ProviderUsageResponse } | null>(null);
  const response = answer?.epoch === epoch && answer.providerKey === providerKey ? answer.response : null;
  const [loading, setLoading] = useState(false);
  const [request, setRequest] = useState(0);
  const requested = useRef<"refresh" | "reread" | null>(null);
  useEffect(() => {
    if (!active || !epoch || !providerKey) return;
    const abort = new AbortController();
    const refresh = requested.current === "refresh";
    const passive = mode === "meter" && !requested.current;
    requested.current = null;
    let timer: number | undefined;
    function whenVisible() {
      if (document.visibilityState === "hidden") {
        document.addEventListener("visibilitychange", whenVisible);
        return;
      }
      document.removeEventListener("visibilitychange", whenVisible);
      setRequest(value => value + 1);
    }
    function stop() {
      abort.abort();
      window.clearTimeout(timer);
      document.removeEventListener("visibilitychange", whenVisible);
    }
    if (passive && document.visibilityState === "hidden") { whenVisible(); return stop; }
    setLoading(true);
    const failed: ProviderUsageResponse = { status: "failed", key: providerKey, supported: mode !== "probe", plan: null,
      limits: [], observedAt: null, tool: null, sourceProviderKey: null };
    const accept = (value: ProviderUsageResponse) => {
      if (abort.signal.aborted) return;
      setAnswer({ epoch, providerKey, response: value });
      // A slow provider gets the full interval after it answers, not another request while it is still busy.
      if (mode === "meter" && value.supported) timer = window.setTimeout(whenVisible, meterInterval);
    };
    // First-time direct Codex usage reads may download the pinned Codex app-server (~160 MB).
    void api.read({ expectedEpoch: epoch, key: providerKey, refresh, passive }, { signal: abort.signal, timeoutMilliseconds: 600_000 })
      .then(value => accept(typeof value?.key === "string" && value.key.toLowerCase() === providerKey.toLowerCase() ? value : failed),
        () => accept(failed))
      .finally(() => { if (!abort.signal.aborted) setLoading(false); });
    return stop;
  }, [api, epoch, providerKey, active, request, mode]);
  const refresh = useCallback(() => { requested.current = "refresh"; setRequest(value => value + 1); }, []);
  const reread = useCallback(() => { requested.current = "reread"; setRequest(value => value + 1); }, []);
  return { response, loading, refresh, reread };
}

/**
 * Why a provider that can report its usage shows none, as a sentence; null while there is usage or nothing to say.
 * Codex and Claude Code are asked through their own command-line program, which `tool` names when it is what is
 * missing.
 */
export function usageNote(response: ProviderUsageResponse | null): { key: MessageKey; tool?: string } | null {
  switch (response?.status) {
    case undefined: case "ok": case "unavailable": case "stale_epoch": return null;
    case "signed_out": return { key: "Sign in to see the usage." };
    case "tool_missing": return response.tool ? { key: "{tool} is not installed on this computer. Install it to see the usage.", tool: response.tool } : { key: "No usage is reported for this account." };
    case "tool_signed_out": return response.tool ? { key: "Sign in to {tool} with this account to see the usage.", tool: response.tool } : { key: "No usage is reported for this account." };
    case "not_available": return { key: "No usage is reported for this account." };
    default: return { key: "The usage could not be read." };
  }
}

/**
 * The Usage section of a subscription provider on the Providers page: its plan, its limits, and a way to read them
 * again. With `whenSupported`, for a provider that may have no usage at all, nothing shows until the host says it has one.
 */
export function ProviderUsagePanel({ epoch, providerKey, api, whenSupported = false, codexPairing }: {
  epoch: string; providerKey: string; api?: Api; whenSupported?: boolean;
  /** For a direct `codex` provider: lets the user pair a `codex-cli` provider or add one to sign in and read usage. */
  codexPairing?: CodexUsagePairing;
}) {
  const { t, locale } = useShellLanguage();
  const { response, loading, refresh } = useProviderUsage(epoch, providerKey, true, api, whenSupported ? "probe" : "panel");
  const [pairingBusy, setPairingBusy] = useState(false);
  const [installProgress, setInstallProgress] = useState<CodexInstallProgress | null>(null);
  const [pairingError, setPairingError] = useState<string | null>(null);
  const alive = useRef(true);
  useEffect(() => { alive.current = true; return () => { alive.current = false; }; }, []);
  useEffect(() => { setPairingError(null); setInstallProgress(null); }, [epoch, providerKey]);

  if (response ? !response.supported : whenSupported) return null;
  const note = usageNote(response);
  const observed = response?.observedAt && !Number.isNaN(new Date(response.observedAt).getTime())
    ? new Date(response.observedAt).toLocaleTimeString(formatLocale(locale), { hour: "2-digit", minute: "2-digit" }) : null;

  const hasLimits = response?.status === "ok" && response.limits.length > 0;
  const needsCodexSetup = !!codexPairing && (response?.status === "tool_missing" || response?.status === "tool_signed_out");
  const cliProviders = codexPairing?.cliProviders ?? [];
  const linkedKey = codexPairing?.linkedProvider
    ? cliProviders.find(item => item.key.toLowerCase() === codexPairing.linkedProvider!.toLowerCase())?.key ?? ""
    : "";
  const sourceCli = response?.sourceProviderKey
    ? cliProviders.find(item => item.key.toLowerCase() === response.sourceProviderKey!.toLowerCase()) ?? null
    : null;
  const targetCli = codexPairing ? suggestedCodexCliProvider(providerKey, codexPairing.linkedProvider, response?.sourceProviderKey, cliProviders) : null;
  const controlsDisabled = loading || pairingBusy || !!codexPairing?.disabled;

  async function selectCliProvider(nextKey: string) {
    if (!codexPairing || pairingBusy) return;
    setPairingBusy(true);
    setPairingError(null);
    try {
      const ok = await codexPairing.onLink(nextKey || null);
      if (!alive.current) return;
      if (ok) refresh();
      else setPairingError(t("The Codex CLI pairing could not be saved."));
    } catch {
      if (alive.current) setPairingError(t("The Codex CLI pairing could not be saved."));
    } finally {
      if (alive.current) setPairingBusy(false);
    }
  }

  async function addCodexCli() {
    if (!codexPairing || pairingBusy) return;
    setPairingBusy(true);
    setPairingError(null);
    setInstallProgress({ message: null, received: null, total: null });
    try {
      const error = await codexPairing.onAddCliProvider(progress => {
        if (alive.current) setInstallProgress(progress);
      });
      if (alive.current && error) setPairingError(error);
    } catch {
      if (alive.current) setPairingError(t("{name} could not be added: {reason}", { name: t("Codex CLI"), reason: "failed" }));
    } finally {
      if (alive.current) { setPairingBusy(false); setInstallProgress(null); }
    }
  }

  return <section className="provider-usage provider-settings-wide" aria-label={t("Usage")} aria-busy={loading || pairingBusy}>
    <header>
      <h4><AppIcon name="usage" size={15} />{t("Usage")}</h4>
      {planLabel(response?.plan) && <Tag minimal round>{planLabel(response?.plan)}</Tag>}
      <span className="provider-usage-spacer" />
      {loading || pairingBusy ? <ActivitySpinner size={14} /> : observed && <span className="bp6-text-muted">{t("updated {time}", { time: observed })}</span>}
      <Button variant="minimal" size="small" icon={<AppIcon name="refresh" size={14} />} disabled={loading || pairingBusy} aria-label={t("Refresh usage")} title={t("Refresh usage")} onClick={refresh} />
    </header>
    {hasLimits ? <>
      <UsageLimitList limits={providerLimits(response!.limits)} />
      {codexPairing && cliProviders.length > 0 && <div className="provider-usage-pairing provider-usage-pairing-subtle">
        <label htmlFor={`codex-usage-pair-${providerKey}`}>{t("Codex CLI provider")}</label>
        <HTMLSelect id={`codex-usage-pair-${providerKey}`} value={linkedKey} disabled={controlsDisabled}
          onChange={event => void selectCliProvider(event.currentTarget.value)}>
          <option value="">{sourceCli ? t("Automatic ({name})", { name: sourceCli.name }) : t("Automatic (matching account)")}</option>
          {cliProviders.map(item => <option key={item.key} value={item.key}>{item.name}</option>)}
        </HTMLSelect>
        {targetCli && <Button variant="minimal" size="small" disabled={controlsDisabled}
          onClick={() => codexPairing.onOpenProvider(targetCli.key)}>{t("Open {name}", { name: targetCli.name })}</Button>}
      </div>}
    </>
      : needsCodexSetup ? <div className="provider-usage-guided">
        <p className="provider-usage-note">
          {t("OpenAI only reports ChatGPT plan usage through Codex CLI, which requires its own sign-in for this account.")}
        </p>
        <div className="provider-usage-pairing">
          {cliProviders.length > 0 && <>
            <label htmlFor={`codex-usage-pair-${providerKey}`}>{t("Codex CLI provider")}</label>
            <HTMLSelect id={`codex-usage-pair-${providerKey}`} value={linkedKey} disabled={controlsDisabled}
              onChange={event => void selectCliProvider(event.currentTarget.value)}>
              <option value="">{t("Automatic (matching account)")}</option>
              {cliProviders.map(item => <option key={item.key} value={item.key}>{item.name}</option>)}
            </HTMLSelect>
            {targetCli && <Button size="small" intent="primary" icon={<AppIcon name="user" size={13} />} disabled={controlsDisabled}
              onClick={() => codexPairing.onOpenProvider(targetCli.key)}>{t("Open {name} to sign in", { name: targetCli.name })}</Button>}
          </>}
          {codexPairing.canAddCliProvider && <Button size="small" intent={cliProviders.length === 0 ? "primary" : "none"}
            icon={installProgress ? <ActivitySpinner size={12} /> : <AppIcon name={response?.status === "tool_missing" ? "download" : "plus"} size={13} />}
            disabled={controlsDisabled} onClick={() => void addCodexCli()}>
            {installProgress ? t("Adding…") : t(response?.status === "tool_missing" ? "Download & add Codex CLI" : "Add Codex CLI")}
          </Button>}
        </div>
        {installProgress && <div className="plugin-provider-progress" role="status">
          <span>{installProgress.message ?? t("Adding…")}{installProgress.total ? ` — ${t("{received} of {total}", { received: downloadSize(installProgress.received), total: downloadSize(installProgress.total) })}` : ""}</span>
          <PaintedProgressBar value={installProgress.total ? (installProgress.received ?? 0) / installProgress.total : undefined} />
        </div>}
      </div>
      : note ? <p className="provider-usage-note">{t(note.key, note.tool ? { tool: note.tool } : undefined)}</p>
      : !response && <p className="provider-usage-note">{t("Reading the usage…")}</p>}
    {pairingError && <p className="provider-usage-error" role="alert">{pairingError}</p>}
  </section>;
}
