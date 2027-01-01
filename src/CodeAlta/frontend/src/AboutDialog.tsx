import { Switch } from "@blueprintjs/core";
import type { AppUpdateResponse, BootSystemInfo } from "#neoastra";
import { CopyButton } from "./ToolCallChrome";
import { availableUpdate, UpdateNotice, updateStatus, type UpdateInstallView } from "./UpdateNotice";
import type { BootStatus } from "#neoastra";
import { useShellLanguage } from "./shellLanguage";
import type { MessageKey } from "./localization";
import { settingText } from "./settings/settingsCatalog";

function recordedText(value: unknown, maxLength: number): string | null {
  return typeof value === "string" && value.length <= maxLength && value.trim().length > 0 &&
    !/[\u0000-\u001f\u007f-\u009f\u202a-\u202e\u2066-\u2069]/u.test(value) ? value : null;
}

type About = { product: string | null; version: string | null; build: string | null; mode: MessageKey };

/** What the running host reported about itself; nothing is inferred when it reported nothing. */
export function aboutFacts(status: BootStatus | undefined, bootError: boolean, demo: boolean): About {
  const browserDemo = demo || status?.state === "demo";
  const verified = !browserDemo && !bootError && !!status;
  const version = verified ? recordedText(status.version, 256) : null;
  const versionKnown = version && version !== "development" ? version : null;
  const buildSuffix = versionKnown?.match(/^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?\+([0-9A-Za-z.-]+)$/u)?.[1];
  return { product: verified ? recordedText(status.productName, 128) : null, version: versionKnown, build: recordedText(buildSuffix, 128),
    mode: browserDemo ? "Browser demo" : bootError ? "Desktop host unavailable" : !status ? "Starting…"
      : status.hostAvailable && recordedText(status.hostEpoch, 256) ? "Desktop app" : "Catalog only" };
}

// The longest path a system gives (the long paths of Windows): a path is never left out for its length.
const longestPath = 32_768;

/**
 * The same validated rows feed the display and the clipboard. Only the display translates the English labels.
 * The version of CodeAlta has a row of its own.
 */
export function systemFacts(system: BootSystemInfo | null | undefined): readonly (readonly [string, string])[] {
  return (system?.facts ?? []).filter(fact => fact.label !== "CodeAlta" && recordedText(fact.label, 128) !== null && recordedText(fact.value, longestPath) !== null)
    .map(fact => [fact.label, fact.value]);
}

/** The About page of Settings: product, version and build of the running app, the .NET it runs with, and the computer it runs on. */
export function AboutSettings({ status, bootError, demo, logo, update, updateInstall, onOpenReleaseNotes, onInstallUpdate, onCancelInstallUpdate, onRestartUpdate, hideReleaseNotes, onHideReleaseNotes, system }: {
  status: BootStatus | undefined; bootError: boolean; demo: boolean; logo?: string;
  /** The result of this run's update check: undefined where there is none to make, null while it runs. */
  update?: AppUpdateResponse | null;
  /** Live state of an in-app update download/install. */
  updateInstall?: UpdateInstallView | null;
  onOpenReleaseNotes?: () => void; onInstallUpdate?: () => void; onCancelInstallUpdate?: () => void; onRestartUpdate?: () => void;
  hideReleaseNotes?: boolean; onHideReleaseNotes?: (hide: boolean) => void;
  /** What the host said of its .NET and of the computer; undefined where there is no host, null until it answered. */
  system?: BootSystemInfo | null;
}) {
  const { t, locale } = useShellLanguage();
  const about = aboutFacts(status, bootError, demo);
  const updates = update === undefined ? null : updateStatus(update);
  const available = availableUpdate(update);
  const product = about.product ?? "CodeAlta", version = about.version ?? t("Development build");
  const facts = systemFacts(system);
  const details = facts.length ? [`${product}: ${version}`, ...facts.map(([label, value]) => `${label}: ${value}`)].join("\n") : `${product} ${version}`;
  return <main className="configuration-page settings-editor about-settings" aria-label={t("About")}>
    <header className="page-heading"><span className="eyebrow">{t("Diagnostics")}</span><h1>{t("About")}</h1></header>
    <section className="about-settings-card">
      {logo && <img className="about-settings-mark" src={logo} alt="" draggable={false} />}
      <div><strong>{product}</strong><span>{version}</span></div>
      <CopyButton text={system === null ? null : details} label={t("Copy the details")} />
    </section>
    <dl className="about-settings-facts" aria-label={t("Running host build information")}>
      <div><dt>{t("Version")}</dt><dd>{version}</dd></div>
      {about.build && <div><dt>{t("Build metadata")}</dt><dd>{about.build}</dd></div>}
      <div><dt>{t("Mode")}</dt><dd>{t(about.mode)}</dd></div>
      {facts.map(([label, value]) => <div key={label} data-system-fact=""><dt>{settingText(locale, label, true)}</dt><dd>{value}</dd></div>)}
      {updates && <div data-setting="about.updates"><dt>{t("Updates")}</dt><dd>{t(updates.key, updates.parameters)}
        {available && <UpdateNotice update={available} locale={locale} title={false} install={updateInstall}
          onOpenReleaseNotes={() => onOpenReleaseNotes?.()} onInstall={onInstallUpdate}
          onCancelInstall={onCancelInstallUpdate} onRestart={onRestartUpdate} />}</dd></div>}
      {onHideReleaseNotes && <div data-setting="about.release_notes.hide_on_startup"><dt>{t("Release notes")}</dt><dd>
        <Switch checked={!!hideReleaseNotes} label={t("Don't show again on startup")} onChange={event => onHideReleaseNotes(event.currentTarget.checked)} />
      </dd></div>}
    </dl>
  </main>;
}
