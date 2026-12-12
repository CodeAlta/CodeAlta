import { Fragment } from "react";
import { Button } from "@blueprintjs/core";
import type { ManagedPolicyResponse } from "#neoastra";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon } from "../AppIcon";
import { permissionModeName } from "../permissionModes";
import { useShellLanguage } from "../shellLanguage";
import { downloadSize, managedPolicyLines, useManagedPolicy, type ManagedPolicyApi } from "./managedPolicy";
import { formatLocale } from "../localization";

/**
 * The policy of the organization on the page of a Copilot provider: what it enforces in every session, where its
 * reading stands (the download of the Copilot runtime the first time), and a way to read it again.
 */
export function ManagedPolicyPanel({ epoch, api, providerKey }: { epoch: string; api: ManagedPolicyApi; providerKey: string }) {
  const state = useManagedPolicy(epoch, api, providerKey);
  return <ManagedPolicyView {...state} providerKey={providerKey} />;
}

export function ManagedPolicyView({ policy, refreshing, refresh, failed, providerKey }: ReturnType<typeof useManagedPolicy> & { providerKey: string }) {
  const { t, locale } = useShellLanguage();
  if (policy && policy.status !== "ok") return null;
  const reading = policy?.copilot;
  const details = reading?.details;
  const size = downloadSize(reading);
  const lines = managedPolicyLines(policy);
  const held = policy?.account === providerKey ? policy : null;
  const readAt = details?.readAt ?? held?.readAt;
  const time = readAt && !Number.isNaN(new Date(readAt).getTime())
    ? new Date(readAt).toLocaleString(formatLocale(locale), { dateStyle: "medium", timeStyle: "short" }) : null;
  const error = failed || details?.state === "failed" || (!details && reading?.state === "failed");
  const unavailable = failed || !details || details.state !== "ready" || details.hasPolicy == null;
  const sourceName = (source: string) => source === "device" ? t("This computer") : source === "server" ? t("Organization") : source;
  const sources = details?.sources.map(sourceName) ?? [];
  const keys = details?.managedKeys ?? held?.managedKeys ?? [];
  return <section className="provider-usage provider-settings-wide managed-policy" aria-label={t("Policy of your organization")} aria-busy={refreshing}>
    <header>
      <h4><AppIcon name="lock" size={15} />{t("Policy of your organization")}</h4>
      <span className="provider-usage-spacer" />
      {refreshing && <ActivitySpinner size={14} />}
      <Button variant="minimal" size="small" icon={<AppIcon name="refresh" size={14} />} disabled={refreshing} aria-label={t("Refresh the policy")}
        title={t("Refresh the policy")} onClick={refresh} />
    </header>
    <div className="managed-policy-meta">
      <span>{policy?.source ?? "GitHub Copilot"}{details && ` · ${details.host}`}{sources.length > 0 && ` · ${sources.join(", ")}`}</span>
      <span>{details?.account ? t("Account") : t("Provider")}: {details?.account ?? providerKey}</span>
      {time && <time dateTime={readAt ?? undefined}>{t("Last read: {time}", { time })}</time>}
    </div>
    {(!unavailable || refreshing || !policy || error) && <div className="provider-usage-note" role="status">
      {!failed && reading?.state === "installing" ? <>{t("Downloading the Copilot runtime…")}{size && <> {t("{received} of {total} MB", size)}</>}</>
        : refreshing || (!policy && !failed) ? t("Reading the policy of your organization…")
        : error ? <div className="managed-policy-failure">
            <p>{t("The policy of your organization could not be read.")}</p>
            {reading?.message && <p>{reading.message}</p>}
            <Button size="small" icon={<AppIcon name="refresh" size={13} />} onClick={refresh}>{t("Try again")}</Button>
          </div>
        : t("Read successfully")}
    </div>}
    {!refreshing && (policy || failed) && (unavailable
      ? <p className="provider-usage-note">{t("Policy details unavailable.")}{" "}
          {keys.length > 0 ? t("Managed keys: {keys}", { keys: keys.join(", ") })
            : !details?.entries.length && (lines.length > 0 ? t("Only the restrictions in effect are known.") : t("No settings were returned."))}</p>
      : !details.hasPolicy ? <p className="provider-usage-note">{t("No organization policy exists.")}</p>
      : !details.restricts && <p className="provider-usage-note">{t("No CodeAlta-enforced restrictions apply.")}</p>)}
    {lines.length > 0 && <div>
      <p className="provider-usage-note">{t("Restrictions across all sessions")}</p>
      <ul className="managed-policy-lines">{lines.map(line => <li key={line.key}>
        {t(line.key, line.mode ? { mode: permissionModeName(line.mode) ? t(permissionModeName(line.mode)!) : line.mode } : undefined)}</li>)}</ul>
    </div>}
    {details && (details.entries.length > 0 || (!unavailable && details.hasPolicy)) && <details className="managed-policy-details">
      <summary>{unavailable ? t("Available policy settings") : t("Full policy details")}</summary>
      {details.entries.length === 0 ? <pre>{"{}"}</pre> : <dl>{details.entries.map((entry, index) => <Fragment key={index}>
        <dt><code>{entry.key || '""'}</code>
          {entry.source && <span className="bp6-text-muted">{sourceName(entry.source)}</span>}
          <span className="managed-policy-badge" data-enforced={entry.enforced || undefined} title={entry.enforced ? undefined : t("Not enforced by CodeAlta")}>
            {entry.enforced ? t("Enforced") : t("Informational")}
          </span>
        </dt>
        <dd><pre>{entry.json}</pre></dd>
      </Fragment>)}</dl>}
    </details>}
    {policy?.supportUrl && <p className="managed-policy-support"><a href={policy.supportUrl} target="_blank" rel="noreferrer">{t("Who to ask")}</a></p>}
  </section>;
}

/**
 * The mark beside a setting the policy of the organization decides: a lock, the words that say so, and where to ask
 * when the organization says where.
 */
export function ManagedPolicyLock({ policy }: { policy: Pick<ManagedPolicyResponse, "supportUrl" | "source"> }) {
  const { t } = useShellLanguage();
  return <p className="settings-field-help managed-policy-lock" data-managed-policy>
    <AppIcon name="lock" size={13} />
    <span title={policy.source ?? undefined}>{t("Set by your organization")}</span>
    {policy.supportUrl && <a href={policy.supportUrl} target="_blank" rel="noreferrer">{t("Who to ask")}</a>}
  </p>;
}
