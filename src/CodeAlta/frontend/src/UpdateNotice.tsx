import { useEffect, useRef, useState } from "react";
import { Button, Callout, OverlayToaster, type ToastProps } from "@blueprintjs/core";
import type { AppRuntimeResponse, AppUpdateInstallState, AppUpdateResponse } from "#neoastra";
import { AppIcon } from "./AppIcon";
import { PaintedProgressBar } from "./PaintedProgressBar";
import { translate, type Locale, type MessageKey } from "./localization";
import { storageSize } from "./storage/storage";

/** A newer version with the command that installs it; null for any other result of the check. */
export type AvailableUpdate = Readonly<{ version: string; command: string; releaseNotes: boolean;
  /** The application can download, install locally and restart itself. */
  canInstall: boolean }>;

export type UpdateInstallPhase = "idle" | "downloading" | "installing" | "ready" | "restarting" | "failed" | "canceled";

/** Live state of an in-app update download, local installation and restart readiness. */
export type UpdateInstallView = Readonly<{
  state: UpdateInstallPhase;
  version: string | null;
  received: number;
  total: number;
  error: string | null;
}>;

const installPhases: readonly string[] = ["idle", "downloading", "installing", "ready", "restarting", "failed", "canceled"];

const parseBytes = (value: string | null | undefined): number => {
  if (!value || !/^\d+$/.test(value)) return 0;
  const parsed = Number(value);
  return Number.isFinite(parsed) ? parsed : 0;
};

/** Parses the host's update install snapshot; unknown states fall back to idle. */
export function updateInstallView(wire: AppUpdateInstallState | null | undefined): UpdateInstallView {
  if (!wire) return { state: "idle", version: null, received: 0, total: 0, error: null };
  return {
    state: (installPhases.includes(wire.state) ? wire.state : "idle") as UpdateInstallPhase,
    version: wire.version ?? null,
    received: parseBytes(wire.receivedBytes),
    total: parseBytes(wire.totalBytes),
    error: wire.error ?? null,
  };
}

/** Progress fraction from 0 to 1 during download when size is known; null otherwise. */
export function updateInstallProgress(install: UpdateInstallView | null | undefined): number | null {
  if (!install || install.state !== "downloading" || install.total <= 0) return null;
  return Math.min(1, Math.max(0, install.received / install.total));
}

/** Whether an update is actively downloading or installing locally. */
export function updateInstallBusy(install: UpdateInstallView | null | undefined): boolean {
  return install?.state === "downloading" || install?.state === "installing";
}

/** Human-readable status text while downloading or installing. */
export function updateInstallText(install: UpdateInstallView, fallbackVersion: string, locale: Locale): string {
  const t = (key: MessageKey, parameters?: Readonly<Record<string, string>>) => translate(locale, key, parameters);
  const version = install.version || fallbackVersion;
  if (install.state === "installing") return t("Installing {version}…", { version });
  if (install.state === "restarting") return t("Restarting CodeAlta…");
  if (install.state === "downloading" && install.total > 0) {
    return t("Downloading {version} — {received} of {total}", {
      version,
      received: storageSize(Math.min(install.received, install.total), locale),
      total: storageSize(install.total, locale),
    });
  }
  return t("Downloading {version}…", { version });
}

export function availableUpdate(update: Pick<AppUpdateResponse, "status" | "latestVersion" | "command" | "releaseNotes" | "canInstall"> | null | undefined): AvailableUpdate | null {
  return update?.status === "available" && update.latestVersion && update.command
    ? { version: update.latestVersion, command: update.command, releaseNotes: !!update.releaseNotes, canInstall: update.canInstall } : null;
}

/**
 * How often the page asks the host whether there is a newer version. The host decides whether its last look
 * at nuget.org is old enough to be made again, so the page may ask often: also when the window comes back.
 */
export const updateCheckInterval = 10 * 60_000;

/**
 * The newer version to announce after a check: one that was not announced yet. The application stays open
 * for days and checks again as time passes; each newer version is announced once.
 */
export function updateToAnnounce(announced: ReadonlySet<string>, update: AvailableUpdate | null, visible = true): AvailableUpdate | null {
  return visible && update && !announced.has(update.version) ? update : null;
}

/** A nonmodal notice kept until dismissed, not a short toast that can be missed while working. */
export function updateNotification(
  update: AvailableUpdate,
  locale: Locale,
  onOpenReleaseNotes: () => void,
  onInstall: () => void,
  options?: {
    install?: UpdateInstallView | null;
    onCancelInstall?: () => void;
    onRestart?: () => void;
    onDismiss?: () => void;
  },
): ToastProps {
  const install = options?.install ?? null;
  const phase = install?.state ?? "idle";
  const intent = phase === "ready" || phase === "restarting" ? "success" : phase === "failed" ? "danger" : "primary";
  const icon = phase === "ready" || phase === "restarting" ? "tick" : phase === "failed" ? "error" : phase === "downloading" ? "download" : "automatic-updates";
  return {
    intent,
    icon,
    timeout: 0,
    onDismiss: expired => { if (!expired) options?.onDismiss?.(); },
    message: <UpdateNotice update={update} locale={locale} install={install}
      onOpenReleaseNotes={onOpenReleaseNotes} onInstall={onInstall}
      onCancelInstall={options?.onCancelInstall} onRestart={options?.onRestart} />,
  };
}

/** Owns the update notice separately from transient messages, whose bounded queue can evict old toasts. */
export function UpdateToaster({ notification }: { notification: ToastProps | null }) {
  const toaster = useRef<OverlayToaster>(null);
  useEffect(() => {
    if (notification) toaster.current?.show(notification, "app-update");
    else toaster.current?.clear();
  }, [notification]);
  return <OverlayToaster ref={toaster} position="bottom-right" maxToasts={1} className="app-update-toaster" />;
}

/** What to say about the update the previous run started; null when none ran. */
export function installedNotice(update: Pick<AppUpdateResponse, "installed" | "currentVersion">): { key: MessageKey; parameters?: Readonly<Record<string, string>>; intent: "success" | "danger" } | null {
  return update.installed === "ok" ? { key: "CodeAlta was updated to {version}.", parameters: { version: update.currentVersion }, intent: "success" }
    : update.installed === "failed" ? { key: "The update did not complete. Run the command in a terminal.", intent: "danger" } : null;
}

/**
 * A .NET runtime that can crash the application (on macOS before 10.0.13, #179): a warning kept until dismissed,
 * with the way to its download page. Null for a runtime that is current.
 */
export function runtimeNotification(runtime: Pick<AppRuntimeResponse, "status" | "version" | "minimumVersion"> | null | undefined, locale: Locale, onDownload: () => void): ToastProps | null {
  if (runtime?.status !== "outdated") return null;
  return { intent: "warning", icon: "warning-sign", timeout: 0,
    message: translate(locale, "CodeAlta runs on .NET {version}, which can make it crash. Update .NET to {minimum} or later.", { version: runtime.version, minimum: runtime.minimumVersion }),
    action: { text: translate(locale, "Download .NET"), onClick: onDownload } };
}

/** What the About page says about updates; null when the check says nothing worth a line. */
export function updateStatus(update: Pick<AppUpdateResponse, "status" | "latestVersion"> | null | undefined): { key: MessageKey; parameters?: Readonly<Record<string, string>> } | null {
  if (!update) return { key: "Checking for updates…" };
  switch (update.status) {
    case "available": return { key: "Version {version} is available.", parameters: { version: update.latestVersion ?? "?" } };
    case "latest": return { key: "You are running the latest version." };
    case "failed": return { key: "The update check failed." };
    default: return null; // A build that is not a published version, or a package that is not published.
  }
}

/**
 * Shows an available update with live download/install progress and a Restart button once ready,
 * or the manual terminal command where self-update is unavailable or failed. It is shown in a toast
 * outside the application's tree as well as in Settings > About and Config Recovery, so it is given its language.
 */
export function UpdateNotice({ update, locale, title = true, install = null, onOpenReleaseNotes, onInstall, onCancelInstall, onRestart }: {
  update: AvailableUpdate; locale: Locale; title?: boolean;
  /** Live state of an in-app update download/install. */
  install?: UpdateInstallView | null;
  onOpenReleaseNotes: () => void;
  /** Downloads and installs the update locally while the app stays running. */
  onInstall?: () => void;
  /** Cancels an active download/install. */
  onCancelInstall?: () => void;
  /** Applies the staged update and restarts CodeAlta immediately. */
  onRestart?: () => void;
}) {
  const t = (key: MessageKey, parameters?: Readonly<Record<string, string>>) => translate(locale, key, parameters);
  const [copied, setCopied] = useState(false);
  const reset = useRef<number | undefined>(undefined);
  useEffect(() => () => window.clearTimeout(reset.current), []);

  const phase = install?.state ?? "idle";
  const version = install?.version || update.version;
  const active = update.canInstall && (phase === "downloading" || phase === "installing");
  const ready = update.canInstall && (phase === "ready" || phase === "restarting");
  const failed = update.canInstall && phase === "failed";
  const progress = updateInstallProgress(install);

  const commandBox = <span className="update-notice-command"><code>{update.command}</code>
    <Button size="small" variant="minimal" icon={<AppIcon name={copied ? "checked" : "copy"} size={14} />}
      aria-label={t(copied ? "Copied" : "Copy update command")} title={t(copied ? "Copied" : "Copy update command")}
      onClick={() => { void navigator.clipboard?.writeText(update.command).then(() => { setCopied(true); window.clearTimeout(reset.current);
        reset.current = window.setTimeout(() => setCopied(false), 1600); }, () => { /* The command stays selectable. */ }); }} /></span>;

  if (active && install) {
    const statusText = updateInstallText(install, update.version, locale);
    const known = progress !== null;
    return <div className="update-notice" data-update-phase={phase}>
      {title && <strong>{t("CodeAlta {version} is available.", { version })}</strong>}
      <div className="update-notice-progress">
        <span className="update-notice-status" role="status">{statusText}</span>
        <PaintedProgressBar intent="primary" stripes={!known} animate={!known} value={known ? progress : undefined} label={statusText} />
      </div>
      <span className="update-notice-actions">
        {onCancelInstall && <Button size="small" variant="minimal" className="update-notice-cancel" onClick={onCancelInstall}>{t("Cancel")}</Button>}
        {update.releaseNotes && <Button className="update-notice-notes" size="small" variant="minimal" onClick={onOpenReleaseNotes}>{t("View release notes")}</Button>}
      </span>
    </div>;
  }

  if (ready) {
    const restarting = phase === "restarting";
    return <div className="update-notice" data-update-phase={phase}>
      {title && <strong>{t("CodeAlta {version} is ready.", { version })}</strong>}
      <span className="update-notice-status" role="status">{restarting ? t("Restarting CodeAlta…") : t("Restart CodeAlta to apply the update.")}</span>
      <span className="update-notice-actions">
        {onRestart && <Button size="small" intent="primary" icon={<AppIcon name="refresh" size={14} />} disabled={restarting} onClick={onRestart}>
          {restarting ? t("Restarting…") : t("Restart")}
        </Button>}
        {update.releaseNotes && <Button className="update-notice-notes" size="small" variant="minimal" onClick={onOpenReleaseNotes}>{t("View release notes")}</Button>}
      </span>
    </div>;
  }

  return <div className="update-notice" data-update-phase={phase}>
    {title && <strong>{t("CodeAlta {version} is available.", { version: update.version })}</strong>}
    {commandBox}
    {failed && <span className="update-notice-error" role="alert">{install?.error || t("The update could not be installed. Run the command in a terminal.")}</span>}
    {update.canInstall && onInstall
      ? <span className="update-notice-actions">
          <Button size="small" intent="primary" icon={<AppIcon name="download" size={14} />} onClick={onInstall}>{failed ? t("Retry") : t("Update")}</Button>
          {update.releaseNotes && <Button className="update-notice-notes" size="small" variant="minimal" onClick={onOpenReleaseNotes}>{t("View release notes")}</Button>}
        </span>
      : <><span className="update-notice-hint">{t("Exit CodeAlta, then run this command in a terminal.")}</span>
        {update.releaseNotes && <Button className="update-notice-notes" size="small" variant="minimal" intent="primary" onClick={onOpenReleaseNotes}>{t("View release notes")}</Button>}</>}
  </div>;
}

/**
 * The update on the screen of a configuration that could not be loaded. A file written by a newer version is
 * the usual reason an installed one cannot read it, and that screen is then all the application shows.
 */
export function RecoveryUpdateNotice({ update, locale, failed, install = null, onOpenReleaseNotes, onInstall, onCancelInstall, onRestart }: {
  update: AvailableUpdate; locale: Locale; /** The update was asked for and could not be started. */ failed: boolean;
  install?: UpdateInstallView | null;
  onOpenReleaseNotes: () => void; onInstall: () => void; onCancelInstall?: () => void; onRestart?: () => void;
}) {
  const t = (key: MessageKey, parameters?: Readonly<Record<string, string>>) => translate(locale, key, parameters);
  const effectiveInstall = failed && (!install || install.state === "idle")
    ? { state: "failed" as const, version: update.version, received: 0, total: 0, error: t("The update could not be started. Run the command in a terminal.") }
    : install;
  return <Callout compact intent="primary" className="config-recovery-update" icon={<AppIcon name="refresh" size={16} />}>
    <div className="config-recovery-update-body">
      <strong>{t("CodeAlta {version} is available.", { version: update.version })}</strong>
      <span>{t("A newer version may have written this file. Update before you change it.")}</span>
      <UpdateNotice update={update} locale={locale} title={false} install={effectiveInstall}
        onInstall={onInstall} onCancelInstall={onCancelInstall} onRestart={onRestart} onOpenReleaseNotes={onOpenReleaseNotes} />
      {failed && !update.canInstall && <span className="config-recovery-update-failure" role="alert">{t("The update could not be started. Run the command in a terminal.")}</span>}
    </div>
  </Callout>;
}
