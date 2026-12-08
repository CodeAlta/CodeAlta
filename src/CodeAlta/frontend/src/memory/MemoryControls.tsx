import { useEffect, useState } from "react";
import { Card, HTMLSelect, InputGroup, ProgressBar, Switch, TagInput } from "@blueprintjs/core";
import type { MemoryOverviewResponse, MemorySettingsDto } from "#neoastra";
import type { MessageKey } from "../localization";
import { SettingsField as Field } from "../SettingsField";
import { useShellLanguage } from "../shellLanguage";
import { formatBytes, memoryModes, modeHelp, modeLabels, settingBounds, settingNumber, snapshotUsage, type NumericSetting } from "./memoryModel";

/**
 * A whole number of `[memory]`: it is saved when the field is left or Enter is pressed, once it is within its bounds;
 * anything else goes back to the saved value.
 */
function NumberField({ id, name, value, disabled, unit, onSave }: {
  id: string; name: NumericSetting; value: number; disabled: boolean; unit?: string; onSave: (value: number) => void;
}) {
  const [typed, setTyped] = useState(String(value));
  useEffect(() => { setTyped(String(value)); }, [value]);
  const [minimum, maximum] = settingBounds[name];
  const parsed = settingNumber(name, typed);
  const commit = () => { if (parsed === null) setTyped(String(value)); else if (parsed !== value) onSave(parsed); };
  return <span className="memory-number">
    <InputGroup id={id} className="memory-number-input" type="number" inputMode="numeric" min={minimum} max={maximum} step={1} value={typed} disabled={disabled}
      intent={parsed === null ? "danger" : "none"} title={`${minimum}–${maximum}`}
      onChange={event => setTyped(event.target.value)} onBlur={commit}
      onKeyDown={event => { if (event.key === "Enter") { event.preventDefault(); commit(); } }} />
    {unit && <span className="memory-number-unit">{unit}</span>}
  </span>;
}

const help = (text: string) => <p className="settings-field-help">{text}</p>;

/**
 * The settings of memory (`[memory]` of the configuration file of the user): whether it is on, the mode of new sessions,
 * the size of the index every session is given, with how full it is now, what is recalled by itself, what protects it
 * from text that came from outside, and the work done in the background, off unless it is turned on. A change is saved
 * at once.
 */
export function MemoryControls({ overview, settings, projectName = null, busy, onSave }: {
  overview: MemoryOverviewResponse; settings: MemorySettingsDto; projectName?: string | null; busy: boolean; onSave: (change: Partial<MemorySettingsDto>) => void;
}) {
  const { t, locale } = useShellLanguage();
  const off = busy || !settings.enabled;
  const usage = snapshotUsage(overview);
  const toggle = (id: string, setting: string, name: keyof MemorySettingsDto, label: MessageKey, text: MessageKey, disabled = off) =>
    <Field setting={setting} label={t(label)} htmlFor={id} notice={help(t(text))}>
      <Switch id={id} className="settings-checkbox" checked={settings[name] === true} disabled={disabled} onChange={event => onSave({ [name]: event.currentTarget.checked })} />
    </Field>;
  const number = (id: string, setting: string, name: NumericSetting, label: MessageKey, text: MessageKey | null, disabled: boolean, unit?: string) =>
    <Field setting={setting} label={t(label)} htmlFor={id} notice={text ? help(t(text)) : undefined}>
      <NumberField id={id} name={name} value={settings[name]} disabled={disabled} unit={unit} onSave={value => onSave({ [name]: value })} />
    </Field>;

  return <>
    <Card className="appearance-settings memory-card-general" aria-labelledby="settings-memory-general-title">
      <h2 id="settings-memory-general-title">{t("Memory")}</h2>
      {toggle("settings-memory-enabled", "memory.enabled", "enabled", "Memory",
        "What you and your agents chose to remember, kept as Markdown files on this computer and given to the sessions of every provider. Off, nothing is read or saved.", busy)}
      <Field setting="memory.default_session_mode" label={t("New sessions")} htmlFor="settings-memory-mode"
        notice={help(`${t(modeHelp[settings.defaultSessionMode] ?? modeHelp.read_write)} ${t("Each session can choose its own mode in its Agent chip.")}`)}>
        <HTMLSelect id="settings-memory-mode" value={settings.defaultSessionMode} disabled={off} onChange={event => onSave({ defaultSessionMode: event.target.value })}>
          {memoryModes.map(mode => <option key={mode} value={mode}>{t(modeLabels[mode])}</option>)}
        </HTMLSelect>
      </Field>
      <div className="settings-field memory-budget" data-state={usage.state}>
        <span className="settings-field-label">
          {projectName ? t("Index given to sessions of {project}", { project: projectName }) : t("Space and user index")}
        </span>
        <span className="memory-budget-numbers" role="status">
          {t("{lines} / {maxLines} lines · {bytes} / {maxBytes}", { lines: overview.snapshotLines, maxLines: overview.snapshotMaxLines,
            bytes: formatBytes(overview.snapshotBytes, locale), maxBytes: formatBytes(overview.snapshotMaxBytes, locale) })}
        </span>
        <div className="memory-budget-meter">
          <ProgressBar value={usage.ratio} animate={false} stripes={false} intent={usage.state === "full" ? "danger" : usage.state === "near" ? "warning" : "primary"} />
        </div>
        {help(t(usage.state === "full" ? "The index is full: the memories that do not fit are found with alta memory search. Promote or delete some, or raise the limits."
          : "One line per memory, its name and what it is about, at the start of each conversation. Agents read a memory whole when they need it."))}
      </div>
      {number("settings-memory-index-lines", "memory.index_max_lines", "indexMaxLines", "Most lines of the index", null, off)}
      {number("settings-memory-index-bytes", "memory.index_max_bytes", "indexMaxBytes", "Most bytes of the index", "A session takes a change of the limits with its next conversation, or once it is compacted.", off, "B")}
    </Card>

    <Card className="appearance-settings memory-card-recall" aria-labelledby="settings-memory-recall-title">
      <h2 id="settings-memory-recall-title">{t("Recall and outside text")}</h2>
      {toggle("settings-memory-auto-recall", "memory.auto_recall", "autoRecall", "Recall with each prompt",
        "Before each turn, CodeAlta searches the memories for what your prompt is about and gives the best ones to the agent. Off, agents search by themselves.")}
      {number("settings-memory-recall-items", "memory.auto_recall_max_items", "autoRecallMaxItems", "Most memories recalled for a prompt", null, off || !settings.autoRecall)}
      {toggle("settings-memory-external", "memory.ignore_external_context", "ignoreExternalContext", "Hold what follows outside text",
        "Once a session read a web page or called an MCP server you did not trust, what it wants to remember waits for your review instead of being saved.")}
      <Field setting="memory.trusted_mcp_servers" label={t("Trusted MCP servers")} htmlFor="settings-memory-trusted"
        notice={help(t("A call to one of these servers does not hold what the session remembers afterwards. Type the id of a server and press Enter."))}>
        <TagInput className="memory-trusted" values={[...settings.trustedMcpServers]} disabled={off || !settings.ignoreExternalContext} addOnBlur addOnPaste separator={/[,\s]+/}
          tagProps={{ minimal: true }} inputProps={{ id: "settings-memory-trusted", "aria-label": t("Trusted MCP servers"), spellCheck: false }}
          onChange={values => onSave({ trustedMcpServers: [...new Set(values.map(value => String(value).trim()).filter(Boolean))] })} />
      </Field>
    </Card>

    <Card className="appearance-settings memory-card-background memory-wide" aria-labelledby="settings-memory-background-title">
      <h2 id="settings-memory-background-title">{t("Work in the background")}</h2>
      <p className="settings-field-help memory-card-lead">{t("Off unless you turn it on: each run is a request to the quick model of the space, without tools, and what it finds waits for your review.")}</p>
      <div className="memory-columns">
        <div>
          {toggle("settings-memory-extract", "memory.auto_extract", "autoExtract", "Learn from idle sessions",
            "When a session rests, CodeAlta reads what you asked and what was answered since its last pass, and proposes what is worth remembering.")}
          {number("settings-memory-extract-idle", "memory.extract_idle_minutes", "extractIdleMinutes", "Idle time before a pass", null, off || !settings.autoExtract, t("min"))}
          {number("settings-memory-extract-turns", "memory.extract_min_turns", "extractMinTurns", "New prompts before a pass", null, off || !settings.autoExtract)}
        </div>
        <div>
          {toggle("settings-memory-consolidate", "memory.auto_consolidate", "autoConsolidate", "Check hygiene periodically",
            "From time to time, CodeAlta looks for memories that repeat each other, went stale or belong in the instructions of the project, and proposes what to do.")}
          {number("settings-memory-consolidate-hours", "memory.consolidate_min_hours", "consolidateMinHours", "Hours between two checks", null, off || !settings.autoConsolidate, t("h"))}
          {number("settings-memory-consolidate-sessions", "memory.consolidate_min_sessions", "consolidateMinSessions", "Sessions between two checks", null, off || !settings.autoConsolidate)}
        </div>
      </div>
      {toggle("settings-memory-cross-provider", "memory.allow_cross_provider_background", "allowCrossProviderBackground", "Allow a cloud model for local sessions",
        "Off, the background work of a session that runs on a local model never goes to a provider in the cloud.", off || !(settings.autoExtract || settings.autoConsolidate))}
      {number("settings-memory-daily-runs", "memory.max_background_runs_per_day", "maxBackgroundRunsPerDay", "Most runs in the background per day", null, off)}
    </Card>
  </>;
}
