import { useState } from "react";
import { Button, Card, HTMLSelect, NumericInput, Switch } from "@blueprintjs/core";
import { closeBehavior, closeBehaviorLabel, closeBehaviors, keepRunningPlace, turnAlertChoices, turnAlertHelp, turnAlertLabel, turnAlertMode, type CloseBehavior, type TurnAlertMode } from "./desktopShell";
import { LandingSettings } from "./landing/LandingSettings";
import { locales, languageNames, preferenceNotice } from "./localization";
import { clampPromptTriggerDelayInput, defaultPromptTriggerDelay, maximumPromptTriggerDelay, minimumPromptTriggerDelay } from "./promptPicker";
import { SettingsField as Field } from "./SettingsField";
import { useShellLanguage } from "./shellLanguage";
import type { ExternalEditorsResponse } from "#neoastra";
import { ExternalEditorSettings, type ExternalEditorSettingsApi } from "./externalEditors/ExternalEditorSettings";
import { SettingControl } from "./settings/SettingControl";
import type { SettingEntry } from "./settings/settingsCatalog";
import type { SettingValueSource } from "./settings/settingValues";

/** Window behavior preferences; their existing stores and shell callbacks remain owned by the window. */
export function GeneralSettings({ remoteControl, closing, keepAwake, deepLinks, turnAlerts, promptPopupDelay, externalEditor, terminalShell, gpuRendering, instance }: {
  /** Whether the sessions that had Remote Control on have it turned on again when CodeAlta starts. */
  remoteControl?: { reconnect: boolean; set: (value: boolean) => void } | null;
  /** What closing the window does; absent where the application cannot stay anywhere without it. */
  closing?: { behavior: CloseBehavior; platform: string; trayIcon?: boolean; set: (value: CloseBehavior) => void } | null;
  /** Whether the computer is kept from going to idle sleep while CodeAlta runs; absent where the window has no host to ask. */
  keepAwake?: { on: boolean; set: (value: boolean) => void } | null;
  /** Whether external codealta:// deep links are enabled; absent where the window has no host to ask. */
  deepLinks?: { on: boolean; blockedByPolicy?: boolean; policyServer?: string | null; set: (value: boolean) => void } | null;
  /** What tells the user that a session is done or waits for them while CodeAlta is in the background; absent where the window has no host to ask. */
  turnAlerts?: { mode: TurnAlertMode; platform: string; set: (value: TurnAlertMode) => void } | null;
  /** Milliseconds to wait after typing a prompt trigger character before opening its popup; absent where the window has no host to ask. */
  promptPopupDelay?: { milliseconds: number; set: (value: number) => void } | null;
  /** The editor folders are opened in beside the code editor; absent where the window has no host to ask. */
  externalEditor?: { api: ExternalEditorSettingsApi; onChanged?: (reply: ExternalEditorsResponse) => void } | null;
  /** The default shell for new terminals, also chosen in a terminal's options. */
  terminalShell?: { entry: SettingEntry; source: SettingValueSource; revision?: unknown } | null;
  /** Whether the GPU draws the windows, from the next start; absent where the system gives no choice. */
  gpuRendering?: { entry: SettingEntry; source: SettingValueSource; revision?: unknown } | null;
  /** The id of this instance (`instance.id`), read and changed through the settings of the host; absent where the window has no host to ask. */
  instance?: { entry: SettingEntry; source: SettingValueSource; revision?: unknown } | null;
}) {
  const { t, locale, choice, issue, setLanguage } = useShellLanguage();
  const [delayDraft, setDelayDraft] = useState<string | null>(null);
  const commitDelay = (raw: string) => {
    const clamped = clampPromptTriggerDelayInput(raw);
    if (clamped !== null && promptPopupDelay && clamped !== promptPopupDelay.milliseconds) promptPopupDelay.set(clamped);
    setDelayDraft(null);
  };
  return <div className="configuration-page settings-card-page" aria-label={t("General")}>
    <header className="page-heading"><span className="eyebrow">{t("Personalization")}</span><h1>{t("General")}</h1></header>
    <div className="settings-grid">
      <Card className="appearance-settings" aria-labelledby="settings-language-title">
        <h2 id="settings-language-title">{t("Language")}</h2>
        <Field setting="general.language" label={t("Language")} htmlFor="settings-language"
          notice={issue && <p role="status" className="notice" data-diagnostic={issue}>{preferenceNotice(locale, "Language", "English", issue)}</p>}>
          <HTMLSelect id="settings-language" value={choice} onChange={event => setLanguage(event.target.value)}>
            <option value="auto">{t("Auto")}</option>{locales.map(value => <option key={value} value={value} lang={value}>{languageNames[value]}</option>)}
          </HTMLSelect>
        </Field>
      </Card>
      <Card className="appearance-settings" aria-labelledby="settings-welcome-title">
        <h2 id="settings-welcome-title">{t("Welcome page")}</h2>
        <LandingSettings />
      </Card>
      {(remoteControl || closing || keepAwake || deepLinks) && <Card className="appearance-settings" aria-labelledby="settings-startup-title">
        <h2 id="settings-startup-title">{t("Startup and closing")}</h2>
        {remoteControl && <Field setting="general.reconnect_remote_control" label={t("Turn Remote Control back on when CodeAlta starts")} htmlFor="settings-reconnect-remote-control"
          notice={<p className="settings-field-help">{t(remoteControl.reconnect
            ? "Sessions that had Remote Control on when CodeAlta exited are connected again."
            : "Remote Control is turned on by hand, for each session.")}</p>}>
          <Switch id="settings-reconnect-remote-control" className="settings-checkbox" checked={remoteControl.reconnect}
            onChange={event => remoteControl.set(event.currentTarget.checked)} />
        </Field>}
        {closing && <Field setting="general.on_close" label={t("When the window is closed")} htmlFor="settings-on-close"
          notice={closing.behavior === "keep" && <p className="settings-field-help">{t(keepRunningPlace(closing.platform, closing.trayIcon))}</p>}>
          <HTMLSelect id="settings-on-close" value={closing.behavior} onChange={event => closing.set(closeBehavior(event.target.value))}>
            {closeBehaviors.map(behavior => <option key={behavior} value={behavior}>{t(closeBehaviorLabel(behavior))}</option>)}
          </HTMLSelect>
        </Field>}
        {keepAwake && <Field setting="general.keep_awake" label={t("Keep computer awake when CodeAlta is running")} htmlFor="settings-keep-awake"
          notice={<p className="settings-field-help">{t(keepAwake.on
            ? "The computer does not go to sleep on its own while CodeAlta runs, even with its window closed. The display still turns off."
            : "The computer sleeps as its power settings say; sessions, automations and reminders wait until it wakes.")}</p>}>
          <Switch id="settings-keep-awake" className="settings-checkbox" checked={keepAwake.on}
            onChange={event => keepAwake.set(event.currentTarget.checked)} />
        </Field>}
        {deepLinks && <Field setting="general.deep_links" label={t("Open codealta:// links")} htmlFor="settings-deep-links"
          notice={<p className="settings-field-help">{deepLinks.blockedByPolicy
            ? deepLinks.policyServer
              ? t("Disabled by your organization’s policy ({server}).", { server: deepLinks.policyServer })
              : t("External codealta:// links are disabled by your organization’s policy.")
            : t(deepLinks.on
              ? "Allow external codealta:// links to open a new session with a prefilled prompt. Prompts are never sent automatically."
              : "External codealta:// links are ignored and unregistered from this computer.")}</p>}>
          <Switch id="settings-deep-links" className="settings-checkbox" checked={!deepLinks.blockedByPolicy && deepLinks.on}
            disabled={!!deepLinks.blockedByPolicy}
            onChange={event => deepLinks.set(event.currentTarget.checked)} />
        </Field>}
      </Card>}
      {gpuRendering && <Card className="appearance-settings" aria-labelledby="settings-graphics-title">
        <h2 id="settings-graphics-title">{t("Graphics")}</h2>
        <Field setting="general.gpu_rendering" label={t("GPU rendering")}
          notice={<><p className="settings-field-help">{t("Automatic turns it off only where the window is known to freeze with it. If the window freezes after you turn it on, end CodeAlta and start it with alta --no-gpu.")}</p>
            <p className="settings-field-help">{t("Applies at next startup")}</p></>}>
          <SettingControl {...gpuRendering} label={t("GPU rendering")} />
        </Field>
      </Card>}
      {turnAlerts && <Card className="appearance-settings" aria-labelledby="settings-notifications-title">
        <h2 id="settings-notifications-title">{t("Notifications")}</h2>
        <Field setting="general.turn_alerts" label={t("When a session is done or waits for you")} htmlFor="settings-turn-alerts"
          notice={<p className="settings-field-help">{t(turnAlertHelp(turnAlerts.mode, turnAlerts.platform))}</p>}>
          <HTMLSelect id="settings-turn-alerts" value={turnAlerts.mode} onChange={event => turnAlerts.set(turnAlertMode(event.target.value))}>
            {[...new Set([...turnAlertChoices(turnAlerts.platform), turnAlerts.mode])].map(mode =>
              <option key={mode} value={mode}>{t(turnAlertLabel(mode, turnAlerts.platform))}</option>)}
          </HTMLSelect>
        </Field>
      </Card>}
      {promptPopupDelay && <Card className="appearance-settings" aria-labelledby="settings-prompt-title">
        <h2 id="settings-prompt-title">{t("Prompt")}</h2>
        <Field setting="general.prompt_popup_delay" label={t("Popup trigger delay (ms)")} htmlFor="settings-prompt-popup-delay"
          notice={<p className="settings-field-help">{t("Milliseconds to wait after typing /, # or @ before opening its popup (0–2000). Set to 0 to open right away.")}</p>}>
          {promptPopupDelay.milliseconds !== defaultPromptTriggerDelay && <Button variant="minimal" size="small"
            title={t("Back to its default")} aria-label={t("Back to its default")}
            onClick={() => { setDelayDraft(null); promptPopupDelay.set(defaultPromptTriggerDelay); }}>{t("Reset")}</Button>}
          <NumericInput id="settings-prompt-popup-delay" className="setting-control-number"
            value={delayDraft ?? String(promptPopupDelay.milliseconds)}
            min={minimumPromptTriggerDelay} max={maximumPromptTriggerDelay}
            stepSize={50} majorStepSize={100} minorStepSize={null} clampValueOnBlur={false} allowNumericCharactersOnly selectAllOnFocus
            onValueChange={(_value, text) => setDelayDraft(text)}
            onButtonClick={(_value, text) => commitDelay(text)}
            onBlur={event => commitDelay(event.currentTarget.value)}
            onKeyDown={event => {
              if (event.key === "Enter") commitDelay(event.currentTarget.value);
              else if (event.key === "Escape" && delayDraft !== null) { event.stopPropagation(); setDelayDraft(null); }
            }} />
        </Field>
      </Card>}
      {externalEditor && <ExternalEditorSettings api={externalEditor.api} onChanged={externalEditor.onChanged} />}
      {terminalShell && <Card className="appearance-settings" aria-labelledby="settings-terminal-title">
        <h2 id="settings-terminal-title">{t("Terminal")}</h2>
        <Field setting="general.terminal_shell" label={t("Shell")} notice={<p className="settings-field-help">{t("Applies to new terminals")}</p>}>
          <SettingControl {...terminalShell} label={t("Shell")} />
        </Field>
      </Card>}
      {instance && <Card className="appearance-settings" aria-labelledby="settings-instance-title">
        <h2 id="settings-instance-title">{t("This instance")}</h2>
        <Field setting="instance.id" label={t("Instance ID")}
          notice={<p className="settings-field-help">{t("The name this CodeAlta uses when automations take issues shared with other instances: a to z, 0 to 9 and -, up to 40 characters. It is public: everyone who can see the repository sees it in its labels and git refs.")}</p>}>
          <SettingControl entry={instance.entry} source={instance.source} revision={instance.revision} label={t("Instance ID")} />
        </Field>
      </Card>}
    </div>
  </div>;
}
