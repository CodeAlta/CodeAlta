import { useEffect, useState, useSyncExternalStore } from "react";
import { ProviderIcon } from "../ProviderIcon";
import { Button, HTMLSelect, InputGroup, Switch } from "@blueprintjs/core";
import type { WorkItemsProjectSettingsResponse, WorkItemsSettings } from "#neoastra";
import type { MessageKey } from "../localization";
import { SettingsFileLocations } from "../SettingsFileLocation";
import { useSettingsFiles, type SettingsFilesApi } from "../settingsFiles";
import { SettingsPage, SettingsUnavailable } from "../SettingsPage";
import type { SettingsNotice } from "../settingsEditing";
import { useShellLanguage } from "../shellLanguage";
import { defaultRunProvider, runModel, useRunModels, type RunModelsLoader, type RunProvider } from "./runsWith";
import { defaultPlansFolder, maximumClosedTaskDays, minimumClosedTaskDays, normalizePlansFolder, plansFolderError, startLabel, workStarts } from "./workItems";
import type { WorkItemsHub } from "./workItemsHub";

const noProviders: readonly RunProvider[] = [];

/**
 * The days a closed task is kept: saved when the field is left or Enter is pressed, once it is a whole number within
 * its bounds; anything else goes back to the saved value.
 */
function DaysField({ value, disabled, label, onSave }: { value: number; disabled: boolean; label: string; onSave: (value: number) => void }) {
  const [typed, setTyped] = useState(String(value));
  useEffect(() => { setTyped(String(value)); }, [value]);
  const parsed = /^\d+$/.test(typed.trim()) ? Number(typed.trim()) : null;
  const valid = parsed !== null && parsed >= minimumClosedTaskDays && parsed <= maximumClosedTaskDays ? parsed : null;
  const commit = () => { if (valid === null) setTyped(String(value)); else if (valid !== value) onSave(valid); };
  return <InputGroup className="work-settings-days" type="number" inputMode="numeric" min={minimumClosedTaskDays} max={maximumClosedTaskDays} step={1}
    value={typed} disabled={disabled} aria-label={label} intent={valid === null ? "danger" : "none"} title={`${minimumClosedTaskDays}–${maximumClosedTaskDays}`}
    onChange={event => setTyped(event.target.value)} onBlur={commit}
    onKeyDown={event => { if (event.key === "Enter") { event.preventDefault(); commit(); } }} />;
}

/**
 * A relative plans folder input: validates before saving on blur or Enter, shows inline validation feedback, and offers
 * a Reset button when changed from its default/inherited state.
 */
function PlansFolderField({ value, placeholder, disabled, label, resetLabel, canReset, onSave, onReset, failedSave, onClearFailedSave }: {
  value: string;
  placeholder: string;
  disabled: boolean;
  label: string;
  resetLabel: string;
  canReset: boolean;
  onSave: (value: string) => void;
  onReset: () => void;
  failedSave?: Readonly<{ draft: string; message: string }> | null;
  onClearFailedSave?: () => void;
}) {
  const { t } = useShellLanguage();
  const [typed, setTyped] = useState(value);
  useEffect(() => { setTyped(value); }, [value]);
  const clientError = plansFolderError(typed);
  const normalizedTyped = normalizePlansFolder(typed);
  const serverError = failedSave && (typed === failedSave.draft || normalizedTyped === failedSave.draft) ? failedSave.message : null;
  const error = clientError ? t(clientError.key, clientError.values) : serverError;
  const commit = () => {
    if (clientError !== null) return;
    if (normalizedTyped !== value) onSave(normalizedTyped);
    else if (typed !== value) setTyped(value);
  };
  return <div className="work-settings-folder-wrap">
    <div className="work-settings-folder-controls">
      {canReset && <Button variant="minimal" size="small" disabled={disabled} onClick={() => { onClearFailedSave?.(); onReset(); }}>{resetLabel}</Button>}
      <InputGroup className="work-settings-folder" value={typed} placeholder={placeholder} disabled={disabled} aria-label={label}
        intent={error ? "danger" : "none"} onChange={event => { setTyped(event.target.value); onClearFailedSave?.(); }} onBlur={commit}
        onKeyDown={event => {
          if (event.key === "Enter") { event.preventDefault(); commit(); }
          if (event.key === "Escape") { event.preventDefault(); setTyped(value); onClearFailedSave?.(); }
        }} />
    </div>
    {error && <small className="work-settings-error" role="alert">{error}</small>}
  </div>;
}

/**
 * Settings page for work items: whether agents may propose follow-up tasks and whether a session shows them,
 * which way of starting comes first, where plans are stored (globally and per project), and what becomes of the tasks
 * and the plans that are closed. A choice is saved at once, in the configuration file of the user (or the project's
 * `.alta/config.toml` for a project override).
 */
export function WorkItemSettings({ hub, project = null, providers = noProviders, loadModels = null, onOpenProviders, epoch = null, onOpenFile, filesApi }: {
  hub: WorkItemsHub;
  /** The currently selected active project, if any, for overriding the plans folder at the project level. */
  project?: Readonly<{ id: string; name: string }> | null;
  /** The enabled providers; the default one is what work starts with when its item names none. */
  providers?: readonly RunProvider[];
  /** Lists the models of a provider. */
  loadModels?: RunModelsLoader | null;
  /** Opens the settings of the providers, where the default is chosen. */
  onOpenProviders?: () => void;
  /** The host epoch; without it the page does not say where the configuration file is. */
  epoch?: string | null;
  /** Called once the code editor was asked to show the configuration file: the window leaves Settings. */
  onOpenFile?: () => void;
  /** Says where the configuration file is and opens it; the host by default. */
  filesApi?: SettingsFilesApi;
}) {
  const { t } = useShellLanguage();
  const provider = defaultRunProvider(providers);
  const offered = useRunModels(provider?.id ?? null, loadModels);
  const starts = runModel(provider, offered.models, null, {});
  const state = useSyncExternalStore(hub.subscribe, hub.getSnapshot, hub.getSnapshot);
  const [busy, setBusy] = useState(false);
  const [notice, setNotice] = useState<SettingsNotice | null>(null);
  const [globalFailedSave, setGlobalFailedSave] = useState<Readonly<{ draft: string; message: string }> | null>(null);
  const [projectState, setProjectState] = useState<WorkItemsProjectSettingsResponse | null>(null);
  const [projectFailedSave, setProjectFailedSave] = useState<Readonly<{ draft: string; message: string }> | null>(null);
  const settings = state.settings;
  const globalPlansFolder = settings.plansFolder || defaultPlansFolder;
  const projectId = project?.id ?? null;
  const projectKnownFolder = projectId ? state.plansFolders[projectId] : undefined;

  useEffect(() => {
    if (!projectId || !state.available || !hub.projectSettings) { setProjectState(null); setProjectFailedSave(null); return; }
    const controller = new AbortController();
    void hub.projectSettings(projectId, controller.signal).then(reply => {
      if (!controller.signal.aborted) setProjectState(reply?.status === "ok" ? reply : null);
    });
    return () => controller.abort();
  }, [hub, projectId, state.available, globalPlansFolder, projectKnownFolder]);

  // Keep the revision primitive and stable so useSettingsFiles does not loop on every render.
  const filesRevision = `${globalPlansFolder}|${projectState?.own ?? ""}|${settings.start}|${settings.completedTasks}|${settings.dismissedTasks}|${settings.completedPlans}|${settings.closedTaskDays}|${settings.propose}|${settings.notify}`;
  // The choices are kept in the configuration file of the user (and the project's when overridden).
  const files = useSettingsFiles({ page: "config", epoch, projectId, revision: filesRevision, onOpened: onOpenFile, setNotice, api: filesApi });
  async function save(change: Partial<WorkItemsSettings>, submittedPlansFolder?: string) {
    setBusy(true); setNotice(null);
    if (submittedPlansFolder !== undefined) setGlobalFailedSave(null);
    const result = hub.saveSettingsDetailed
      ? await hub.saveSettingsDetailed({ ...settings, ...change })
      : { ok: await hub.saveSettings({ ...settings, ...change }), message: null };
    setBusy(false);
    if (!result.ok && submittedPlansFolder !== undefined && result.message) {
      setGlobalFailedSave({ draft: submittedPlansFolder, message: result.message });
    }
    setNotice(result.ok ? { key: "Saved.", intent: "success" } : { key: "The operation did not complete.", intent: "danger" });
  }
  async function saveProjectPlansFolder(next: string | null) {
    if (!projectId || !hub.saveProjectSettings) return;
    setBusy(true); setNotice(null); setProjectFailedSave(null);
    const reply = await hub.saveProjectSettings(projectId, next);
    setBusy(false);
    if (reply?.status === "ok") {
      setProjectState(reply);
      setNotice({ key: "Saved.", intent: "success" });
    } else {
      if (reply?.message) setProjectFailedSave({ draft: next ?? "", message: reply.message });
      setNotice({ key: "The operation did not complete.", intent: "danger" });
    }
  }
  const row = (title: MessageKey, detail: MessageKey, control: React.ReactNode, setting: string) =>
    <label className="work-settings-row" data-setting={setting}><span><strong>{t(title)}</strong><small>{t(detail)}</small></span>{control}</label>;
  // A closed task can also be kept for some days; a plan is kept or deleted.
  const closing = (value: string, onChange: (next: string) => void, label: MessageKey, task = true) =>
    <HTMLSelect aria-label={t(label)} value={value} disabled={busy} onChange={event => onChange(event.target.value)}>
      <option value="delete">{t("Delete the file")}</option>
      <option value="keep">{t("Keep the file")}</option>
      {task && <option value="keep_for_days">{t("Keep the file, then delete it")}</option>}
    </HTMLSelect>;
  const expiring = settings.completedTasks === "keep_for_days" || settings.dismissedTasks === "keep_for_days";
  const inheritedPlansFolder = projectState?.inherited || globalPlansFolder;

  return <SettingsPage className="work-settings" label={t("Work items")} group="Agent & models" title="Work items"
    description="The follow-up tasks agents propose, and plans." notice={notice} loading={!state.loaded} busy={busy} onReload={() => void hub.refresh()}>
    {!state.available ? <SettingsUnavailable loading={!state.loaded} icon="task" title="Work items are unavailable in this window." /> : <>
      <SettingsFileLocations files={files} disabled={busy} />
      <section className="work-settings-group">
        <h2>{t("Proposals")}</h2>
        {row("Let agents propose follow-up tasks", "When an agent finds a real gap, a problem or an improvement beside what it was asked, it writes a task for you to decide on.",
          <Switch checked={settings.propose} disabled={busy} aria-label={t("Let agents propose follow-up tasks")} onChange={event => void save({ propose: event.currentTarget.checked })} />, "work_items.propose")}
        {row("Show proposals in the session", "A session shows the tasks it proposed and the plan it had approved as cards over its top right corner. Without it they are only in the Work items tab.",
          <Switch checked={settings.notify} disabled={busy} aria-label={t("Show proposals in the session")} onChange={event => void save({ notify: event.currentTarget.checked })} />, "work_items.notify")}
      </section>
      <section className="work-settings-group">
        <h2>{t("Starting work")}</h2>
        {row("Start by default", "The way of starting that the cards and the Work items tab put first.",
          <HTMLSelect aria-label={t("Start by default")} value={settings.start} disabled={busy} onChange={event => void save({ start: event.target.value })}>
            {workStarts.map(start => <option key={start} value={start}>{t(startLabel(start))}</option>)}
          </HTMLSelect>, "work_items.start")}
        {provider && <div className="work-settings-row" data-setting="work_items.default_provider"><span><strong>{t("Default provider and model")}</strong>
          <small>{t("What a new session runs with when the session that proposed the work is not known. Change it before starting, in the Work items tab.")}</small></span>
          <div className="work-settings-default"><span data-default-run className="with-logo"><ProviderIcon providerKey={provider.id} size={14} />{[provider.name, starts.modelId, starts.reasoningEffort].filter(Boolean).join(" · ")}</span>
            {onOpenProviders && <Button size="small" variant="outlined" onClick={onOpenProviders}>{t("Providers")}</Button>}</div></div>}
      </section>
      <section className="work-settings-group">
        <h2>{t("Closed tasks")}</h2>
        {row("When a task is completed", "A kept task stays in its folder with the status done, and shows under Closed.",
          closing(settings.completedTasks, completedTasks => void save({ completedTasks }), "When a task is completed"), "work_items.completed_tasks")}
        {row("When a task is dismissed", "A kept task stays in its folder with the status dismissed, and shows under Closed.",
          closing(settings.dismissedTasks, dismissedTasks => void save({ dismissedTasks }), "When a task is dismissed"), "work_items.dismissed_tasks")}
        {row("Days before deleting a closed task", "A task kept with “Keep the file, then delete it” is deleted this many days after it was closed. Its short id is then no longer a chip in conversations.",
          <DaysField value={settings.closedTaskDays} disabled={busy || !expiring} label={t("Days before deleting a closed task")} onSave={closedTaskDays => void save({ closedTaskDays })} />,
          "work_items.closed_task_days")}
      </section>
      <section className="work-settings-group">
        <h2>{t("Plans")}</h2>
        <div className="work-settings-row" data-setting="work_items.plans_folder">
          <span>
            <strong>{t("Plans folder")}</strong>
            <small>{t("Folder where plan files are kept, relative to each project. A project can override it in .alta/config.toml. Changing it does not move existing plan files.")}</small>
          </span>
          <PlansFolderField value={globalPlansFolder} placeholder={defaultPlansFolder} disabled={busy} label={t("Plans folder")}
            resetLabel={t("Reset")} canReset={globalPlansFolder !== defaultPlansFolder}
            onSave={plansFolder => void save({ plansFolder: plansFolder || defaultPlansFolder }, plansFolder || defaultPlansFolder)}
            onReset={() => void save({ plansFolder: defaultPlansFolder }, defaultPlansFolder)}
            failedSave={globalFailedSave} onClearFailedSave={() => setGlobalFailedSave(null)} />
        </div>
        {project && projectState && !projectState.sharesGlobalConfig && <div className="work-settings-row" data-setting="work_items.plans_folder.project">
          <span>
            <strong>{t("Plans folder for {project}", { project: project.name })}</strong>
            <small>{t("Overrides the default in this project’s .alta/config.toml, shared with the repository. Leave empty to inherit ({folder}).", { folder: inheritedPlansFolder })}</small>
          </span>
          <PlansFolderField value={projectState.own ?? ""} placeholder={t("Inherited: {folder}", { folder: inheritedPlansFolder })} disabled={busy}
            label={t("Plans folder for {project}", { project: project.name })} resetLabel={t("Use inherited")} canReset={projectState.own !== null}
            onSave={plansFolder => void saveProjectPlansFolder(plansFolder || null)}
            onReset={() => void saveProjectPlansFolder(null)}
            failedSave={projectFailedSave} onClearFailedSave={() => setProjectFailedSave(null)} />
        </div>}
        {row("When a plan is completed", "A kept plan stays in its folder with the status done, and shows under Closed.",
          closing(settings.completedPlans, completedPlans => void save({ completedPlans }), "When a plan is completed", false), "work_items.completed_plans")}
      </section>
    </>}
  </SettingsPage>;
}
