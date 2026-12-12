import { useEffect, useRef, useState } from "react";
import { Button, Callout, Card, HTMLSelect, InputGroup, Switch, Tag, type Intent } from "@blueprintjs/core";
import { ActivitySpinner } from "../../ActivitySpinner";
import { AppIcon } from "../../AppIcon";
import { ConfirmPopover } from "../../ConfirmPopover";
import type { MessageKey } from "../../localization";
import { SettingsField as Field } from "../../SettingsField";
import { useShellLanguage } from "../../shellLanguage";
import { isProfileName, persistentName, profileKind, readSite, withSite, type BrowserSettingsChange, type BrowserSettingsView,
  type ChromeDownloadProgress, type ChromeDownloadStatus } from "./model";
import { formatLocale } from "../../localization";
import { PaintedProgressBar } from "../../PaintedProgressBar";
import { storageSize } from "../../storage/storage";

/** The calls of the settings page to its plugin. Each answer is the settings of now, read as `readBrowserSettings` reads them. */
export type BrowserSettingsApi = Readonly<{
  get: (signal: AbortSignal) => Promise<BrowserSettingsView>;
  set: (change: BrowserSettingsChange) => Promise<BrowserSettingsView>;
  /** Opens a persistent profile in its browser, with no agent, for the user to sign in. */
  open: (name: string, browser: string | null) => Promise<BrowserSettingsView>;
  remove: (name: string) => Promise<BrowserSettingsView>;
  checkChrome: () => Promise<BrowserSettingsView>;
  removeChrome: () => Promise<BrowserSettingsView>;
  downloadChrome: (signal: AbortSignal, progress: (update: ChromeDownloadProgress) => void) => Promise<BrowserSettingsView>;
  /** Calls the listener with the settings each time the plugin says they changed; the function it gives stops it. */
  changes: (listener: (settings: BrowserSettingsView) => void) => () => void;
}>;

type Notice = Readonly<{ text: string; intent: Intent }>;
const program = "program";

function downloadError(code: string | null): MessageKey {
  switch (code) {
    case "checksum": return "Chrome for Testing failed verification. Download it again.";
    case "busy_elsewhere": return "Another download is in progress.";
    case "disk": return "Could not install Chrome for Testing. Check free space and permissions.";
    default: return "Could not download Chrome for Testing. Check the network connection.";
  }
}

function ChromeDownload({ api, status, offer, busy, run }: {
  api: BrowserSettingsApi; status: ChromeDownloadStatus; offer: boolean; busy: boolean;
  run: (call: () => Promise<BrowserSettingsView>, saved: null) => Promise<void>;
}) {
  const { t, locale } = useShellLanguage();
  const controller = useRef<AbortController | null>(null);
  const [progress, setProgress] = useState<ChromeDownloadProgress | null>(null);
  const [confirm, setConfirm] = useState(false);
  useEffect(() => () => controller.current?.abort(), [api]);
  const { version, size, installedVersion, stable, newerStable } = status;
  const installed = installedVersion === version;
  const download = () => run(async () => {
    const abort = new AbortController();
    controller.current = abort;
    setProgress({ received: 0, installing: false, error: null });
    let error: MessageKey | null = null;
    try {
      const view = await api.downloadChrome(abort.signal, update => {
        if (update.error) error = downloadError(update.error);
        else setProgress(update);
      });
      return error ? { ...view, error: t(error) } : view;
    } catch {
      const view = await api.get(new AbortController().signal);
      return abort.signal.aborted ? view : { ...view, error: t(downloadError(null)) };
    } finally { controller.current = null; setProgress(null); }
  }, null);

  return <Field setting="plugins.browser.chrome_for_testing" label="Chrome for Testing" notice={<>
    {offer && !installed && !progress && <p className="settings-field-help">{t("No external browser was found. Sandboxed sessions need one.")}</p>}
    {progress && <div role="status">
      {progress.installing ? t("Installing…") : `${t("Downloading…")} ${storageSize(progress.received, locale)} / ${storageSize(size, locale)}`}
      <PaintedProgressBar label="Chrome for Testing" value={progress.installing ? undefined : progress.received / size} stripes={progress.installing} animate={progress.installing} />
    </div>}
    {stable && <p className="settings-field-help">{newerStable
      ? t("Chrome Stable {version} is newer. Check for a CodeAlta update to get a newer download.", { version: stable })
      : t("Chrome Stable: {version}", { version: stable })}</p>}
  </>}>
    <span className="browser-settings-add">
      {progress ? <Button size="small" text={t("Cancel")} onClick={() => controller.current?.abort()} /> : <>
        <span>{installedVersion ? t("Your version {version}", { version: installedVersion }) : t("Not installed")}</span>
        {!installed && <Button size="small" intent={offer ? "primary" : "none"} disabled={busy} icon={<AppIcon name="download" size={14} />}
          text={t(installedVersion ? "Update to {version} ({size})" : "Download {version} ({size})", { version, size: storageSize(size, locale) })} onClick={() => void download()} />}
        <Button size="small" disabled={busy} text={t("Check for updates")} onClick={() => void run(api.checkChrome, null)} />
        {installedVersion && <span className="browser-settings-delete">
          <Button size="small" intent="danger" variant="minimal" text={t("Remove")} disabled={busy} onClick={() => setConfirm(true)} />
          {confirm && <ConfirmPopover always intent="danger" busy={busy} placement="bottom-end" title={t("Remove Chrome for Testing?")} subject={installedVersion}
            detail={t("Your browser profiles are kept.")} confirmLabel={t("Remove")}
            onConfirm={() => { setConfirm(false); void run(api.removeChrome, null); }} onCancel={() => setConfirm(false)} />}
        </span>}
      </>}
    </span>
  </Field>;
}

/**
 * The settings page of the Browser plugin, in Settings > Extensions > Browser: the browser sessions get (Automatic, one found, or a
 * program), the profile they browse in, the persistent profiles, the use of the user's own browser and its sites, and the browsers found
 * with the evidence Automatic reads.
 */
export function BrowserSettings({ api }: { api: BrowserSettingsApi }) {
  const { t, locale } = useShellLanguage();
  const [settings, setSettings] = useState<BrowserSettingsView | null>(null);
  const [unread, setUnread] = useState(false);
  const [busy, setBusy] = useState(false);
  const [notice, setNotice] = useState<Notice | null>(null);
  const [path, setPath] = useState<string | null>(null);
  const [newProfile, setNewProfile] = useState("");
  const [site, setSite] = useState({ allowed: "", blocked: "" });
  const [deleting, setDeleting] = useState<string | null>(null);
  useEffect(() => api.changes(setSettings), [api]);
  useEffect(() => {
    const controller = new AbortController();
    api.get(controller.signal).then(value => { if (!controller.signal.aborted) { setSettings(value); setUnread(false); } },
      () => { if (!controller.signal.aborted) setUnread(true); });
    return () => controller.abort();
  }, [api]);

  if (!settings) return unread
    ? <Callout intent="danger" compact role="alert">{t("The settings could not be read.")}</Callout>
    : <div className="browser-settings-loading" role="status" aria-busy="true"><ActivitySpinner size={18} label={t("Loading…")} /></div>;

  const say = (key: MessageKey, intent: Intent) => setNotice({ text: t(key), intent });
  async function run(call: () => Promise<BrowserSettingsView>, saved: MessageKey | null = "Saved.") {
    if (busy) return;
    setBusy(true); setNotice(null);
    try {
      const answer = await call();
      setSettings(answer);
      if (answer.error) setNotice({ text: answer.error, intent: "danger" });
      else if (answer.notice) setNotice({ text: answer.notice, intent: "success" });
      else if (saved) say(saved, "success");
    } catch { say("The settings could not be changed.", "danger"); }
    finally { setBusy(false); }
  }
  const change = (value: BrowserSettingsChange) => run(() => api.set(value));
  const embedded = settings.browsers.filter(browser => browser.engine === "embedded");
  const external = settings.browsers.filter(browser => browser.engine !== "embedded");
  const found = settings.browsers.some(browser => browser.id === settings.browser);
  const choice = settings.browser === "auto" || (["codealta", "chrome-for-testing"].includes(settings.browser) && !found) ? "auto" : found ? settings.browser : program;
  const kind = profileKind(settings.profile);
  const typedPath = path ?? (choice === program ? settings.browser : "");
  const date = (value: string) => new Date(value).toLocaleString(formatLocale(locale), { dateStyle: "medium", timeStyle: "short" });
  const addSite = (list: "allowed" | "blocked") => {
    const value = readSite(site[list]);
    if (!value) { say("A site is a host name, such as github.com.", "danger"); return; }
    setSite({ ...site, [list]: "" });
    void change(list === "allowed" ? { allowedSites: withSite(settings.user.allowedSites, value) } : { blockedSites: withSite(settings.user.blockedSites, value) });
  };
  const sites = (list: "allowed" | "blocked", values: readonly string[]) => <div className="browser-settings-sites">
    {values.length === 0
      ? <span className="settings-field-help">{t("None")}</span>
      : values.map(value => <Tag key={value} minimal onRemove={busy ? undefined : () => void change(list === "allowed"
        ? { allowedSites: values.filter(item => item !== value) } : { blockedSites: values.filter(item => item !== value) })}>{value}</Tag>)}
    <span className="browser-settings-add">
      <InputGroup id={`browser-settings-${list}`} small value={site[list]} placeholder="github.com" disabled={busy} aria-label={t(list === "allowed" ? "Allowed sites" : "Blocked sites")}
        onChange={event => setSite({ ...site, [list]: event.target.value })} onKeyDown={event => { if (event.key === "Enter") addSite(list); }} />
      <Button size="small" text={t("Add")} disabled={busy || !site[list].trim()} onClick={() => addSite(list)} />
    </span>
  </div>;

  return <div className="settings-grid browser-settings">
    {notice && <Callout className="browser-settings-notice" intent={notice.intent} compact role={notice.intent === "success" ? "status" : "alert"}>{notice.text}</Callout>}
    <Card className="appearance-settings" aria-labelledby="browser-settings-browser-title">
      <h2 id="browser-settings-browser-title">{t("Browser")}</h2>
      {settings.chrome && <ChromeDownload api={api} status={settings.chrome} offer={external.length === 0} busy={busy} run={run} />}
      <Field setting="plugins.browser.browser" label={t("Browser of the sessions")} htmlFor="browser-settings-browser"
        notice={<p className="settings-field-help" data-browser-choice>{settings.choice
          ? t("A session gets {name}: {reason}.", { name: settings.choice.name, reason: settings.choice.reason })
          : settings.refusal}</p>}>
        <HTMLSelect id="browser-settings-browser" value={choice} disabled={busy} onChange={event => {
          const value = event.target.value;
          if (value === program) { setPath(""); return; }
          setPath(null);
          void change({ browser: value });
        }}>
          {embedded.map(browser => <option key={browser.id} value={browser.id}>{browser.name}</option>)}
          <option value="auto">{settings.automatic ? t("Automatic external ({name})", { name: settings.automatic.name }) : t("Automatic external")}</option>
          {external.map(browser => <option key={browser.id} value={browser.id}>{browser.name}</option>)}
          <option value={program}>{t("A program…")}</option>
        </HTMLSelect>
      </Field>
      {(choice === program || path !== null) && <Field label={t("Program")} htmlFor="browser-settings-program">
        <span className="browser-settings-add">
          <InputGroup id="browser-settings-program" small value={typedPath} disabled={busy} placeholder={t("The path of the program")} onChange={event => setPath(event.target.value)} />
          <HTMLSelect value={settings.engine ?? "chromium"} disabled={busy} aria-label={t("Engine")} onChange={event => void change({ engine: event.target.value as "chromium" | "firefox" })}>
            <option value="chromium">Chromium</option>
            <option value="firefox">Firefox</option>
          </HTMLSelect>
          <Button size="small" intent="primary" text={t("Apply")} disabled={busy || !typedPath.trim()} onClick={() => { setPath(null); void change({ browser: typedPath.trim(), engine: settings.engine ?? "chromium" }); }} />
        </span>
      </Field>}
      <Field setting="plugins.browser.profile" label={t("Profile of the sessions")} htmlFor="browser-settings-profile"
        notice={<p className="settings-field-help">{t(kind === "isolated" ? "A new private profile for each session, deleted when its browser closes."
          : kind === "persistent" ? "A profile CodeAlta keeps for agents: sign in once, and sessions keep those sign-ins."
          : "The user's own browser and sign-ins: each session asks first, then each new site.")}</p>}>
        <HTMLSelect id="browser-settings-profile" value={kind === "persistent" ? `persistent:${persistentName(settings.profile)}` : kind} disabled={busy}
          onChange={event => void change({ profile: event.target.value === "persistent:default" ? "persistent" : event.target.value })}>
          <option value="isolated">{t("Isolated")}</option>
          {[...new Set(["default", ...settings.persistentProfiles])].map(name => <option key={name} value={`persistent:${name}`}>{t("Persistent: {name}", { name })}</option>)}
          <option value="user" disabled={!settings.user.enabled}>{t("Your own browser")}</option>
        </HTMLSelect>
      </Field>
      <Field setting="plugins.browser.headless" label={t("Without a window")} htmlFor="browser-settings-headless">
        <Switch id="browser-settings-headless" className="settings-checkbox" checked={settings.headless} disabled={busy} onChange={event => void change({ headless: event.currentTarget.checked })} />
      </Field>
      <Field setting="plugins.browser.evaluate_script" label={t("Scripts in pages")} htmlFor="browser-settings-script"
        notice={<p className="settings-field-help">{t("Gives sessions evaluate_script, which runs JavaScript in the page.")}</p>}>
        <Switch id="browser-settings-script" className="settings-checkbox" checked={settings.evaluateScript} disabled={busy} onChange={event => void change({ evaluateScript: event.currentTarget.checked })} />
      </Field>
      {settings.embeddedKeepsSignIns === null ? null : <Field setting="plugins.browser.embedded_keeps_sign_ins" label={t("Keep the sign-ins of the built-in browser")} htmlFor="browser-settings-embedded-sign-ins"
        notice={<p className="settings-field-help">{t(settings.embeddedPrivateOnly
          ? "This macOS cannot keep them apart for each session: the built-in browser starts without sign-ins. That takes macOS 14 or later."
          : "Each session keeps its own cookies and sign-ins when CodeAlta ends. Off, each start begins without them.")}</p>}>
        <Switch id="browser-settings-embedded-sign-ins" className="settings-checkbox" checked={settings.embeddedKeepsSignIns && !settings.embeddedPrivateOnly} disabled={busy || settings.embeddedPrivateOnly}
          onChange={event => void change({ embeddedKeepsSignIns: event.currentTarget.checked })} />
      </Field>}
    </Card>
    <Card className="appearance-settings" aria-labelledby="browser-settings-profiles-title" data-setting="plugins.browser.persistent_profiles">
      <h2 id="browser-settings-profiles-title">{t("Persistent profiles")}</h2>
      <p className="settings-field-help">{t("Open a profile to sign in to the sites agents use: the browser opens it with no agent. Close it before sessions browse in it.")}</p>
      {[...new Set(["default", ...settings.persistentProfiles])].map(name => <div key={name} className="browser-settings-profile" data-browser-profile={name}>
        <code>{name}</code>
        <span className="browser-settings-profile-actions">
          <Button size="small" icon={<AppIcon name="open" size={14} />} text={t("Open to sign in")} disabled={busy} onClick={() => void run(() => api.open(name, null), null)} />
          {settings.persistentProfiles.includes(name) && <span className="browser-settings-delete">
            <Button size="small" variant="minimal" intent="danger" icon={<AppIcon name="trash" size={14} />} aria-label={t("Delete {name}", { name })} disabled={busy} onClick={() => setDeleting(name)} />
            {deleting === name && <ConfirmPopover always intent="danger" busy={busy} placement="bottom-end" title={t("Delete this profile?")} subject={name}
              detail={t("Its sign-ins and its data are deleted.")} confirmLabel={t("Delete")}
              onConfirm={() => { setDeleting(null); void run(() => api.remove(name), null); }} onCancel={() => setDeleting(null)} />}
          </span>}
        </span>
      </div>)}
      <span className="browser-settings-add">
        <InputGroup id="browser-settings-new-profile" small value={newProfile} placeholder={t("New profile name")} disabled={busy} intent={newProfile && !isProfileName(newProfile) ? "danger" : "none"}
          onChange={event => setNewProfile(event.target.value)} />
        <Button size="small" text={t("Open to sign in")} disabled={busy || !isProfileName(newProfile)} onClick={() => { const name = newProfile; setNewProfile(""); void run(() => api.open(name, null), null); }} />
      </span>
    </Card>
    <Card className="appearance-settings" aria-labelledby="browser-settings-user-title">
      <h2 id="browser-settings-user-title">{t("Your own browser")}</h2>
      <Field setting="plugins.browser.user_profile_enabled" label={t("Let sessions ask for your browser")} htmlFor="browser-settings-user"
        notice={<p className="settings-field-help">{t("A session asks you first, then for each new site. Chrome and Edge 144 or later need remote debugging turned on at chrome://inspect/#remote-debugging (edge://inspect/#remote-debugging); Firefox is started again on your profile once you close it.")}</p>}>
        <Switch id="browser-settings-user" className="settings-checkbox" checked={settings.user.enabled} disabled={busy} onChange={event => void change({ userProfileEnabled: event.currentTarget.checked })} />
      </Field>
      <Field setting="plugins.browser.allowed_sites" label={t("Allowed sites")}>{sites("allowed", settings.user.allowedSites)}</Field>
      <Field setting="plugins.browser.blocked_sites" label={t("Blocked sites")}>{sites("blocked", settings.user.blockedSites)}</Field>
    </Card>
    <Card className="appearance-settings" aria-labelledby="browser-settings-found-title" data-setting="plugins.browser.browsers_found">
      <h2 id="browser-settings-found-title">{t("Browsers found")}</h2>
      {settings.browsers.length === 0
        ? <p className="settings-field-help">{t("No browser was found on this computer.")}</p>
        : <table className="browser-settings-found"><tbody>
          {settings.browsers.map(browser => <tr key={browser.id} data-browser={browser.id}>
            <td><strong>{browser.name}</strong>{browser.version && <span className="browser-settings-version"> {browser.version}</span>}
              {browser.isDefault && <Tag minimal className="browser-settings-default">{t("Default")}</Tag>}</td>
            <td className="browser-settings-used">{browser.lastUsed ? t("Used {date}", { date: date(browser.lastUsed) }) : browser.measurable ? t("No use found") : t("Use not readable")}</td>
          </tr>)}
        </tbody></table>}
    </Card>
  </div>;
}
