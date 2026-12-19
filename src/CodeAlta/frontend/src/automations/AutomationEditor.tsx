import { useEffect, useMemo, useRef, useState } from "react";
import { TriggerIcon } from "./TriggerIcon";
import { Button, ButtonGroup, Callout, FormGroup, HTMLSelect, InputGroup, Menu, MenuDivider, MenuItem, NumericInput, PopoverNext, SegmentedControl, Switch, TextArea } from "@blueprintjs/core";
import type { AutomationPublishTarget, AutomationScriptItem, AutomationTriggerItem, AutomationTriggerTypeItem, WorkspaceProject } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { AppWindow } from "../AppWindow";
import { machineState } from "../machines/machines";
import { useMachines, useRemoteChoices } from "../machines/RunOnChip";
import { machineRunProviders, onMachine } from "../machines/machineProviderNames";
import { isBuiltInTier, readAdaptiveTier } from "../modelTiers";
import { SessionSettingsChip, useSessionSettingsChoices } from "../sessionSettings/SessionSettingsChip";
import { sessionSettingsApi } from "../sessionSettings/sessionSettingsApi";
import { unattendedSessionSpace, type Space } from "../spaces/spaces";
import { useShellLanguage } from "../shellLanguage";
import type { RunProvider } from "../workItems/runsWith";
import { dayName, formProblem, formSettings, inputOf, placedElsewhere, isIntegration, isSchedule as schedule, isSourceType, maximumCommandLength, maximumFolderLength, maximumLabelLength, maximumNameLength, maximumPromptLength, maximumRunsAtOnce, maximumTriggers, needsProject,
  newSourceTrigger, newTrigger, scriptArgumentsTemplate, sessionSettingsOf, triggerLabel, triggerTone, triggerTypes, weekDays, type AutomationForm, type TriggerType } from "./automations";
import { SourceTriggerFields } from "./SourceTriggerFields";
import type { AutomationsHub } from "./automationsHub";
import { IntegrationTriggerFields, type IntegrationContext } from "./IntegrationTriggerFields";
import { AutonomyFields } from "./AutonomyFields";
import { RunsOnField } from "./RunsOnField";
import { formatLocale } from "../localization";

const hours = [1, 2, 3, 4, 6, 8, 12];

/** The next times a schedule being written is due, asked of the host a moment after the last change. */
function TriggerPreview({ hub, trigger }: { hub: AutomationsHub; trigger: AutomationTriggerItem }) {
  const { t, locale } = useShellLanguage();
  const [preview, setPreview] = useState<Readonly<{ times: readonly string[]; problem: string | null }> | null>(null);
  const key = JSON.stringify(trigger);
  useEffect(() => {
    const abort = new AbortController();
    const timer = setTimeout(() => { void hub.preview(trigger, abort.signal).then(value => { if (!abort.signal.aborted) setPreview(value); }); }, 250);
    return () => { clearTimeout(timer); abort.abort(); };
  }, [hub, key]);
  if (!preview) return null;
  if (preview.problem) return <p className="automation-trigger-preview" data-problem role="alert">{preview.problem}</p>;
  if (preview.times.length === 0) return null;
  const format = (value: string) => {
    try { return new Intl.DateTimeFormat(formatLocale(locale), { weekday: "short", day: "numeric", month: "short", hour: "2-digit", minute: "2-digit" }).format(new Date(value)); }
    catch { return value; }
  };
  return <p className="automation-trigger-preview"><span>{t("Next")}</span>{preview.times.slice(0, 3).map(time => <time key={time} dateTime={time}>{format(time)}</time>)}</p>;
}

function Times({ value, disabled, onChange }: { value: readonly string[]; disabled: boolean; onChange: (value: readonly string[]) => void }) {
  const { t } = useShellLanguage();
  return <span className="automation-times">
    {value.map((time, index) => <span key={index} className="automation-time">
      <input type="time" value={time} disabled={disabled} aria-label={t("Time")} onChange={event => { if (event.target.value) onChange(value.map((other, at) => at === index ? event.target.value : other)); }} />
      {value.length > 1 && <Button variant="minimal" size="small" disabled={disabled} icon={<AppIcon name="close" size={12} />} aria-label={t("Remove this time")} title={t("Remove this time")}
        onClick={() => onChange(value.filter((_, at) => at !== index))} />}
    </span>)}
    {value.length < 6 && <Button variant="minimal" size="small" disabled={disabled} icon={<AppIcon name="plus" size={13} />} aria-label={t("Add a time")} title={t("Add a time")}
      onClick={() => onChange([...value, value.includes("12:00") ? "18:00" : "12:00"])} />}
  </span>;
}

export function TriggerRow({ hub, trigger, chat, disabled, onChange, onRemove, context, sources = [] }: {
  hub: AutomationsHub; trigger: AutomationTriggerItem;
  /** The triggers of sources: those of CodeAlta and those of the running plugins. */
  sources?: readonly AutomationTriggerTypeItem[];
  /** Whether the automation runs in no project: its command then runs in the home folder. */
  chat: boolean;
  disabled: boolean; onChange: (value: AutomationTriggerItem) => void; onRemove: () => void;
  /** Around a trigger of another tool: where the automation runs and whether it is saved as shown; null outside the editor. */
  context?: IntegrationContext | null;
}) {
  const { t, locale } = useShellLanguage();
  const set = (change: Partial<AutomationTriggerItem>) => onChange({ ...trigger, ...change });
  return <li className="automation-trigger">
    <span className="automation-trigger-icon" data-file-tone={triggerTone(trigger.type)}><TriggerIcon type={trigger.type} size={15} /></span>
    <div className="automation-trigger-fields">
      <HTMLSelect value={trigger.type} disabled={disabled} aria-label={t("Trigger")} onChange={event => {
        const source = sources.find(candidate => candidate.type === event.target.value);
        onChange(source ? newSourceTrigger(source) : newTrigger(event.target.value as TriggerType));
      }}>
        {triggerTypes.map(type => <option key={type} value={type}>{t(triggerLabel(type))}</option>)}
        {sources.map(source => <option key={source.type} value={source.type}>{source.pluginId ? source.displayName : t(triggerLabel(source.type))}</option>)}
        {/* A trigger whose plugin is not running stays as it is written. */}
        {isSourceType(trigger.type) && !sources.some(source => source.type === trigger.type) && <option value={trigger.type}>{trigger.type}</option>}
      </HTMLSelect>
      {trigger.type === "hourly" && <>
        <span>{t("every")}</span>
        <HTMLSelect value={trigger.every} disabled={disabled} aria-label={t("Hours between runs")} onChange={event => set({ every: Number(event.target.value) })}>
          {hours.map(value => <option key={value} value={value}>{t(value === 1 ? "{count} hour" : "{count} hours", { count: value })}</option>)}
        </HTMLSelect>
        <span>{t("at minute")}</span>
        <NumericInput className="automation-minute" value={trigger.minute} min={0} max={59} disabled={disabled} buttonPosition="none" aria-label={t("Minute")}
          onValueChange={value => { if (Number.isInteger(value) && value >= 0 && value <= 59) set({ minute: value }); }} />
      </>}
      {trigger.type === "weekly" && <ButtonGroup className="automation-days" aria-label={t("Days")}>
        {weekDays.map(day => <Button key={day} size="small" disabled={disabled} active={trigger.days.includes(day)} aria-pressed={trigger.days.includes(day)}
          onClick={() => set({ days: trigger.days.includes(day) ? trigger.days.filter(other => other !== day) : [...trigger.days, day] })}>{dayName(day, locale)}</Button>)}
      </ButtonGroup>}
      {(trigger.type === "daily" || trigger.type === "weekly") && <><span>{t("at")}</span><Times value={trigger.at} disabled={disabled} onChange={at => set({ at: [...at] })} /></>}
      {trigger.type === "cron" && <InputGroup className="automation-cron" value={trigger.expression ?? ""} disabled={disabled} spellCheck={false} maxLength={128}
        aria-label={t("Cron expression")} placeholder="0 9 * * 1-5" onChange={event => set({ expression: event.target.value })} />}
      {trigger.type === "pull_request" && <HTMLSelect value={trigger.event} disabled={disabled} aria-label={t("Event")}
        onChange={event => set({ event: event.target.value, ...(event.target.value === "labeled" ? {} : { label: null }) })}>
        <option value="opened">{t("is opened")}</option><option value="updated">{t("receives commits")}</option><option value="labeled">{t("is labeled")}</option>
      </HTMLSelect>}
      {trigger.type === "issue" && <HTMLSelect value={trigger.event === "labeled" || trigger.event === "ready" ? trigger.event : "opened"} disabled={disabled} aria-label={t("Event")}
        onChange={event => set({ event: event.target.value, label: null })}>
        <option value="opened">{t("is opened")}</option><option value="labeled">{t("is labeled")}</option><option value="ready">{t("is ready for an agent")}</option>
      </HTMLSelect>}
      {(trigger.type === "issue" && (trigger.event === "labeled" || trigger.event === "ready") || trigger.type === "pull_request" && trigger.event === "labeled") &&
        <InputGroup className="automation-label-filter" value={trigger.label ?? ""} disabled={disabled} spellCheck={false} maxLength={maximumLabelLength} aria-label={t("Label")}
          placeholder={trigger.event === "ready" ? "ready-for-agent" : trigger.type === "pull_request" ? "review" : "triage"} onChange={event => set({ label: event.target.value })} />}
      {trigger.type === "jira" && <HTMLSelect value={trigger.event === "updated" ? "updated" : "created"} disabled={disabled} aria-label={t("Event")} onChange={event => set({ event: event.target.value })}>
        <option value="created">{t("is created")}</option><option value="updated">{t("is updated")}</option>
      </HTMLSelect>}
      {trigger.type === "command" && <>
        <InputGroup className="automation-command" value={trigger.command ?? ""} disabled={disabled} spellCheck={false} maxLength={maximumCommandLength}
          aria-label={t("Command")} placeholder="gh run watch 123 --exit-status" onChange={event => set({ command: event.target.value })} />
        <span>{t("in")}</span>
        <InputGroup className="automation-command-folder" value={trigger.folder ?? ""} disabled={disabled} spellCheck={false} maxLength={maximumFolderLength}
          aria-label={t("Working folder")} title={t("Working folder")} placeholder={t(chat ? "Home folder" : "Project folder")}
          onChange={event => set({ folder: event.target.value })} />
      </>}
      {(trigger.type === "issue" || trigger.type === "pull_request") && <HTMLSelect value={trigger.authors} disabled={disabled} aria-label={t("Authors")} onChange={event => set({ authors: event.target.value })}>
        <option value="trusted">{t("by a member")}</option><option value="anyone">{t("by anyone")}</option>
      </HTMLSelect>}
      {schedule(trigger) && <TriggerPreview hub={hub} trigger={trigger} />}
      {isIntegration(trigger.type) && trigger.integration && context && <IntegrationTriggerFields hub={hub} trigger={trigger} context={context} disabled={disabled} onChange={onChange} />}
      {isSourceType(trigger.type) && <SourceTriggerFields trigger={trigger} source={sources.find(source => source.type === trigger.type) ?? null} disabled={disabled} onChange={onChange} />}
    </div>
    <Button variant="minimal" size="small" disabled={disabled} icon={<AppIcon name="trash" size={14} />} aria-label={t("Remove this trigger")} title={t("Remove this trigger")} onClick={onRemove} />
  </li>;
}

/** The script of the library an automation runs, and its arguments: a JSON object, its parameters said below. */
function ScriptFields({ scripts, form, disabled, edit }: {
  scripts: readonly AutomationScriptItem[]; form: AutomationForm; disabled: boolean; edit: (change: Partial<AutomationForm>) => void;
}) {
  const { t } = useShellLanguage();
  const script = scripts.find(candidate => candidate.name === form.script);
  return <FormGroup label={t("Script")} labelFor="automation-script" className="automation-script-group">
    <HTMLSelect id="automation-script" fill value={form.script} disabled={disabled} onChange={event => {
      const next = scripts.find(candidate => candidate.name === event.target.value);
      edit({ script: event.target.value, scriptArguments: form.scriptArguments.trim() ? form.scriptArguments : scriptArgumentsTemplate(next?.parameters ?? []) });
    }}>
      {!form.script && <option value="" />}
      {form.script && !script && <option value={form.script}>{form.script}</option>}
      {scripts.map(candidate => <option key={candidate.name} value={candidate.name}>{candidate.name}</option>)}
    </HTMLSelect>
    {script?.description && <p className="automation-script-description">{script.description}</p>}
    {form.script && !script && scripts.length > 0 && <p className="automation-script-description" data-problem role="alert">{t("This script is not in the library.")}</p>}
    <TextArea className="automation-script-arguments" fill value={form.scriptArguments} disabled={disabled} spellCheck={false} aria-label={t("Arguments")}
      placeholder={"{ }"} onChange={event => edit({ scriptArguments: event.target.value })} />
    {script && script.parameters.length > 0 && <p className="automation-script-parameters">
      {script.parameters.map(parameter => <code key={parameter.name} title={parameter.description ?? undefined}>{`${parameter.name}${parameter.required ? "" : "?"}: ${parameter.type ?? "unknown"}`}</code>)}
    </p>}
    {/* A script that only calls back into plugins or tools runs alone: what it may do is said here, nobody approves it. */}
    <Switch className="automation-script-direct" checked={form.withoutModel} disabled={disabled} label={t("Run without a model")}
      onChange={event => edit({ withoutModel: event.currentTarget.checked, writes: event.currentTarget.checked && form.writes })} />
    {form.withoutModel && <>
      <p className="automation-script-description">{t("No session and no model: the script runs alone, with the alta commands that change nothing, those of plugins, and the tools that read.")}</p>
      <Switch className="automation-script-direct" checked={form.writes} disabled={disabled} label={t("It may edit files and run commands")}
        onChange={event => edit({ writes: event.currentTarget.checked })} />
      {form.writes && <p className="automation-script-description">{t("In the sandbox of Runs with; without one only in your own configuration.")}</p>}
    </>}
  </FormGroup>;
}

/**
 * The window that writes an automation: its name, where it runs, what starts it, the prompt it sends and what its
 * sessions run with (the Agent chip of the composer). Saving writes its configuration file; nothing runs before that.
 */
export function AutomationEditor({ hub, initial, projects, providers, spaces = null, epoch, onClose, onSaved }: {
  hub: AutomationsHub; initial: AutomationForm;
  /** The projects an automation can run in. */
  projects: readonly WorkspaceProject[];
  /** The enabled providers, the default one first. */
  providers: readonly RunProvider[];
  /** The spaces, which say where its runs are and so whose tiers of models they take; null where there are none. */
  spaces?: readonly Space[] | null;
  epoch: string | null | undefined;
  onClose: () => void;
  /** Called once the automation is written, with whether it is to run now. */
  onSaved: (id: string, run: boolean) => void;
}) {
  const { t } = useShellLanguage();
  const [form, setForm] = useState(initial);
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const name = useRef<HTMLInputElement>(null);
  const edit = (change: Partial<AutomationForm>) => { setForm(current => ({ ...current, ...change })); setProblem(null); };
  // A try runs the automation as it is saved: the form must still show it so.
  const unchanged = useMemo(() => JSON.stringify(form) === JSON.stringify(initial), [form, initial]);
  const project = projects.find(candidate => candidate.id === form.projectId);
  // The machines this computer reaches: paired ones, and those of a linked server, which gets the automation sealed for them.
  const reachable = useMachines(epoch);
  // Placed on a machine, it runs with a provider of that machine: the chip lists the machine's providers and models, named as it names them.
  // A machine reached through a server answers too, through the relay: an automation needs no permission to start sessions there.
  const machine = useRemoteChoices(epoch, form.runsOn, null, undefined, true).choices;
  const machineProviders = form.runsOn ? machineRunProviders(machine) : null;
  const runProviders = machineProviders ?? providers;
  const elsewhere = placedElsewhere(form);
  const spaceId = form.space ?? (spaces ? unattendedSessionSpace(spaces, project?.id ?? null) : null);
  const api = useMemo(() => {
    const base = epoch ? sessionSettingsApi(epoch, project?.id ?? null, project?.path ?? null, spaceId) : null;
    if (base && form.runsOn && machine && machineProviders) return onMachine(base, form.runsOn, machine);
    // The tiers of models are those of this computer, in the space of its runs: placed elsewhere, the form offers none.
    return base && elsewhere ? { ...base, tiers: null } : base;
  }, [epoch, project?.id, project?.path, form.runsOn, machine, elsewhere, spaceId]);
  const settings = sessionSettingsOf(form);
  const choices = useSessionSettingsChoices(api, runProviders, null, settings);
  const [kind, setKind] = useState<"prompt" | "script">(initial.script ? "script" : "prompt");
  // More options opens by itself for an automation that uses one.
  const [more, setMore] = useState(!!initial.maxRuns && initial.maxRuns > 1);
  // Whom it may be published to on the server of its machine: the team of the machine, the organization, beside the person.
  const [targets, setTargets] = useState<readonly AutomationPublishTarget[]>([]);
  useEffect(() => {
    if (!form.runsOn) { setTargets([]); return; }
    const abort = new AbortController();
    void hub.publishTargets(form.runsOn, abort.signal).then(value => { if (!abort.signal.aborted) setTargets(value); });
    return () => abort.abort();
  }, [hub, form.runsOn]);
  // The triggers of sources: those of CodeAlta and those of the running plugins.
  const [sources, setSources] = useState<readonly AutomationTriggerTypeItem[]>([]);
  useEffect(() => {
    const abort = new AbortController();
    void hub.triggerTypes(abort.signal).then(value => { if (!abort.signal.aborted) setSources(value); });
    return () => abort.abort();
  }, [hub]);
  const [scripts, setScripts] = useState<readonly AutomationScriptItem[]>([]);
  // The scripts of the project it runs in come first, then yours.
  useEffect(() => {
    const abort = new AbortController();
    void hub.scripts(form.projectId, abort.signal).then(value => { if (!abort.signal.aborted) setScripts(value); });
    return () => abort.abort();
  }, [hub, form.projectId]);
  function choose(next: "prompt" | "script") {
    setKind(next);
    if (next === "prompt") { edit({ script: "" }); return; }
    const first = form.script ? null : scripts[0];
    if (first) edit({ script: first.name, scriptArguments: form.scriptArguments.trim() ? form.scriptArguments : scriptArgumentsTemplate(first.parameters) });
  }

  async function save(run: boolean) {
    const missing = kind === "script" && !form.script.trim() ? "Choose a script." : formProblem(form);
    if (missing) { setProblem(t(missing)); return; }
    setBusy(true);
    const outcome = await hub.save(inputOf(form), form.projectId && form.storeInProject ? form.projectId : null);
    setBusy(false);
    if (outcome.ok && outcome.id) onSaved(outcome.id, run);
    else setProblem(outcome.message ?? t("The automation could not be saved."));
  }
  // An event is one of the repository of a project: a chat has none.
  const add = <Menu>{triggerTypes.map(type => {
    const missing = needsProject({ type }) && !form.projectId;
    return <MenuItem key={type} icon={<span data-file-tone={triggerTone(type)}><TriggerIcon type={type} size={15} /></span>} text={t(triggerLabel(type))}
      disabled={missing} label={missing ? t("Needs a project") : undefined} onClick={() => edit({ triggers: [...form.triggers, newTrigger(type)] })} />;
  })}
    {sources.length > 0 && <MenuDivider />}
    {sources.map(source => {
      const missing = source.needsProject && !form.projectId;
      return <MenuItem key={source.type} icon={<span data-file-tone={triggerTone(source.type)}><TriggerIcon type={source.type} size={15} /></span>}
        text={source.pluginId ? source.displayName : t(triggerLabel(source.type))} title={source.description ?? undefined} disabled={missing}
        label={missing ? t("Needs a project") : source.script && !form.script && !form.prompt.trim() ? t("With its script") : undefined} onClick={() => addSource(source)} />;
    })}</Menu>;
  // A trigger of a plugin that comes with its script, added to an automation that does nothing yet, makes it run that script.
  function addSource(source: AutomationTriggerTypeItem) {
    const triggers = [...form.triggers, newSourceTrigger(source)];
    if (!source.script || form.script || form.prompt.trim()) { edit({ triggers }); return; }
    setKind("script");
    edit({ triggers, script: source.script.name, scriptArguments: source.script.argumentsJson ?? "", withoutModel: source.script.withoutModel, writes: source.script.writes,
      name: form.name || source.displayName });
  }

  const clearCustomTier = (tier: string) => tier && !isBuiltInTier(tier) && !readAdaptiveTier(tier).adaptive ? "" : tier;
  return <AppWindow storageKey="codealta.desktop.window.automation.v1" className="automation-editor-dialog" titleId="automation-editor-title"
    title={t(form.id ? "Edit automation" : "New automation")} preferredSize={viewport => ({ width: Math.min(760, viewport.width - 40), height: Math.min(820, viewport.height - 40) })}
    minimumSize={{ width: 520, height: 420 }} onClose={onClose} closeLabel={t("Close")} onOpened={() => name.current?.focus()} keepOnOutsidePress
    onCancel={event => { event.preventDefault(); onClose(); }} onKeyDown={event => event.stopPropagation()}>
    <form className="automation-editor" onSubmit={event => { event.preventDefault(); void save(false); }}>
      <div className="automation-editor-body">
        <FormGroup label={t("Name")} labelFor="automation-name">
          <InputGroup id="automation-name" inputRef={name} value={form.name} disabled={busy} maxLength={maximumNameLength} placeholder={t("Nightly review")}
            onChange={event => edit({ name: event.target.value })} />
        </FormGroup>
        <div className="automation-editor-row">
          <FormGroup label={t("Runs in")} labelFor="automation-project">
            <HTMLSelect id="automation-project" fill value={form.projectId ?? ""} disabled={busy}
              onChange={event => edit({ projectId: event.target.value || null, storeInProject: event.target.value ? form.storeInProject : false, agent: "", tier: clearCustomTier(form.tier) })}>
              <option value="">{t("A chat, in no project")}</option>
              {form.projectId && !project && <option value={form.projectId}>{t("Unavailable project")}</option>}
              {projects.map(candidate => <option key={candidate.id} value={candidate.id}>{candidate.name}</option>)}
            </HTMLSelect>
          </FormGroup>
          {!form.storeInProject && <FormGroup label={t("Space")} labelFor="automation-space">
            <HTMLSelect id="automation-space" fill value={form.space ?? ""} disabled={busy}
              onChange={event => edit({ space: event.target.value || null, agent: "", tier: clearCustomTier(form.tier) })}>
              <option value="">{t("Automatic")}</option>
              {form.space && !spaces?.some(candidate => candidate.id === form.space) &&
                <option value={form.space}>{t("Unavailable space: {id}", { id: form.space })}</option>}
              {spaces?.map(candidate => <option key={candidate.id} value={candidate.id}>{candidate.name}</option>)}
            </HTMLSelect>
          </FormGroup>}
          {project && <FormGroup label={t("Stored in")}>
            <SegmentedControl size="small" value={form.storeInProject ? "project" : "user"} disabled={busy} onValueChange={value => edit({ storeInProject: value === "project", space: value === "project" ? null : form.space, tier: value === "project" ? clearCustomTier(form.tier) : form.tier })}
              options={[{ value: "user", label: t("My configuration") }, { value: "project", label: t("The project") }]} />
          </FormGroup>}
          {/* Another machine, or the machines with some tags, run it while this computer is closed; always shown, so that it is found. */}
          <RunsOnField hub={hub} form={form} reachable={reachable} disabled={busy} edit={edit} />
          {/* On a machine of a team the person maintains, or of the organization: whose automation it is, which then runs as their service identity. */}
          {!form.storeInProject && form.runsOn && (targets.length > 0 || form.publishTo) && <FormGroup label={t("Publish to")} labelFor="automation-publish"
            helperText={form.publishTo ? t("It runs as a service identity, with account credentials only.") : undefined}>
            <HTMLSelect id="automation-publish" fill value={form.publishTo ?? ""} disabled={busy} onChange={event => edit({ publishTo: event.target.value || null })}>
              <option value="">{t("Me")}</option>
              {form.publishTo && !targets.some(target => target.scope === form.publishTo) && <option value={form.publishTo}>{t("Unavailable team or organization")}</option>}
              {targets.map(target => <option key={target.scope} value={target.scope}>
                {target.scope === "organization" ? target.name : t("Team {name}", { name: target.name })}</option>)}
            </HTMLSelect>
          </FormGroup>}
        </div>
        <FormGroup label={t("Starts")}>
          <ul className="automation-triggers">
            {form.triggers.length === 0 && <li className="automation-trigger">
              <span className="automation-trigger-icon" data-file-tone="muted"><AppIcon name="hand" size={15} /></span>
              <div className="automation-trigger-fields"><span>{t("When you run it")}</span></div></li>}
            {form.triggers.map((trigger, index) => <TriggerRow key={index} hub={hub} trigger={trigger} chat={!form.projectId} disabled={busy} sources={sources}
              context={{ projectId: form.projectId, runsOn: form.runsOn, prompt: form.prompt, savedId: form.id, saved: unchanged, index }}
              onChange={value => edit({ triggers: form.triggers.map((other, at) => at === index ? value : other) })}
              onRemove={() => edit({ triggers: form.triggers.filter((_, at) => at !== index) })} />)}
          </ul>
          {form.triggers.length < maximumTriggers && <PopoverNext content={add} placement="bottom-start">
            <Button size="small" variant="minimal" disabled={busy} icon={<AppIcon name="plus" size={14} />} endIcon={<AppIcon name="chevronDown" size={13} />}>{t("Add a trigger")}</Button>
          </PopoverNext>}
        </FormGroup>
        {/* A prompt, or a script of the library, offered once the library has one. */}
        {(scripts.length > 0 || kind === "script") && <SegmentedControl size="small" className="automation-kind" value={kind} disabled={busy}
          onValueChange={value => choose(value === "script" ? "script" : "prompt")} options={[{ value: "prompt", label: t("Prompt") }, { value: "script", label: t("Script") }]} />}
        {kind === "prompt" ? <FormGroup label={t("Prompt")} labelFor="automation-prompt" className="automation-prompt-group">
          <TextArea id="automation-prompt" fill value={form.prompt} disabled={busy} maxLength={maximumPromptLength} spellCheck
            placeholder={t("What the session does each time, written for a session that starts with nothing else.")} onChange={event => edit({ prompt: event.target.value })} />
        </FormGroup> : <ScriptFields scripts={scripts} form={form} disabled={busy} edit={edit} />}
        {/* What its sessions run with: the Agent chip of the composer, and its form. */}
        <FormGroup label={t("Runs with")} className="automation-runs-with">
          <SessionSettingsChip id="automation" providers={runProviders} choices={choices} value={settings} disabled={busy} onChange={next => edit(formSettings(next))} />
        </FormGroup>
        <AutonomyFields autonomy={form.autonomy} permissionMode={form.permissionMode || null} disabled={busy} onChange={autonomy => edit({ autonomy })} />
        <div className="automation-editor-switches">
          <Switch checked={form.enabled} disabled={busy} label={t("Enabled")} onChange={event => edit({ enabled: event.currentTarget.checked })} />
          {form.triggers.length > 0 && <Switch checked={form.catchUp} disabled={busy} label={t("Catch up on what was missed while CodeAlta was closed")}
            onChange={event => edit({ catchUp: event.currentTarget.checked })} />}
        </div>
        {/* A notification of CodeAlta when a run ends: its click opens the session of the run. A run placed on another machine
            ends there, which tells this computer nothing: the switch is for the automations that run here. */}
        {!elsewhere && <div className="automation-editor-switches automation-editor-notify">
          <Switch checked={form.notify !== ""} disabled={busy} label={t("Notify me when a run ends")}
            onChange={event => edit({ notify: event.currentTarget.checked ? "always" : "" })} />
          {form.notify !== "" && <SegmentedControl size="small" value={form.notify} disabled={busy} aria-label={t("Notify me when a run ends")}
            onValueChange={value => edit({ notify: value === "failures" ? "failures" : "always" })}
            options={[{ value: "always", label: t("Every run") }, { value: "failures", label: t("Failures only") }]} />}
        </div>}
        {/* What most automations leave as it is: how many of its runs work at once on a machine. */}
        <Button className="automation-more-options" size="small" variant="minimal" disabled={busy} endIcon={<AppIcon name={more ? "chevronDown" : "chevronRight"} size={13} />}
          text={t(more ? "Fewer options" : "More options")} aria-expanded={more} onClick={() => setMore(value => !value)} />
        {more && !form.withoutModel && <FormGroup label={t("Label of its runs")} labelFor="automation-label"
          helperText={t("Every session of a run gets this label for sessions, created at the first run when there is none. Empty: a label of the name of the automation.")}>
          <InputGroup id="automation-label" value={form.label ?? ""} disabled={busy} maxLength={64} spellCheck={false} placeholder={form.name.trim() || undefined}
            onChange={event => edit({ label: event.target.value })} />
        </FormGroup>}
        {more && <FormGroup label={t("Runs at once on a machine")} labelFor="automation-max-runs"
          helperText={t("How many runs of this automation work at the same time on one machine; with 1, a run waits for the previous one to end.")}>
          <NumericInput id="automation-max-runs" min={1} max={maximumRunsAtOnce} stepSize={1} minorStepSize={null} majorStepSize={null} clampValueOnBlur disabled={busy}
            value={form.maxRuns ?? 1} onValueChange={value => edit({ maxRuns: Number.isFinite(value) && value > 1 ? Math.min(Math.round(value), maximumRunsAtOnce) : null })} />
        </FormGroup>}
        {problem && <Callout intent="danger" compact role="alert">{problem}</Callout>}
      </div>
      <footer className="automation-editor-footer">
        <Button onClick={onClose}>{t("Cancel")}</Button>
        <Button disabled={busy} icon={<AppIcon name="play" size={14} />} onClick={() => void save(true)}>{t("Save and run")}</Button>
        <Button type="submit" intent="primary" loading={busy}>{t("Save")}</Button>
      </footer>
    </form>
  </AppWindow>;
}
