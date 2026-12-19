// What the page knows of an automation without asking the host: how a trigger reads, what a form holds, the
// templates a new one can start from.
import type { AutomationAllowedToolItem, AutomationAutonomyItem, AutomationInput, AutomationItem, AutomationRunItem, AutomationTriggerItem, AutomationTriggerTypeItem, SessionOptionsChoice } from "#neoastra";
import type { IconName } from "../AppIcon";
import type { Locale, MessageKey } from "../localization";
import { sessionTierLabel } from "../modelTiers";
import { permissionModeName } from "../permissionModes";
import { notSandboxed } from "../sandbox/sandboxChoices";
import { sessionOptionsOf, storedSessionOptions } from "../sessionSettings/sessionOptions";
import type { SessionSettings } from "../sessionSettings/sessionSettings";
import { formatLocale } from "../localization";

export type Translate = (key: MessageKey, parameters?: Readonly<Record<string, string | number>>) => string;
export type IntegrationType = "jira_version" | "jira_query" | "slack" | "incident_io" | "webhook";
export type TriggerType = "hourly" | "daily" | "weekly" | "cron" | "issue" | "pull_request" | "jira" | "command" | IntegrationType;
export const triggerTypes: readonly TriggerType[] = ["hourly", "daily", "weekly", "cron", "issue", "pull_request", "jira", "command", "jira_version", "jira_query", "slack", "incident_io", "webhook"];
/** The triggers of other tools: their settings, secrets included as references, are in `integration`. */
export const integrationTypes: readonly IntegrationType[] = ["jira_version", "jira_query", "slack", "incident_io", "webhook"];
export const isIntegration = (type: string): type is IntegrationType => (integrationTypes as readonly string[]).includes(type);
/** Whether a trigger of another tool can write the answer of its run back to the source of its event. */
export const canReply = (type: string): boolean => type === "jira_query" || type === "slack" || type === "incident_io";
/** Whether the events of a trigger are pushed to a hook of a server, for a machine of that server. */
export const isHooked = (type: string): boolean => type === "incident_io" || type === "webhook";
/** The days as the host names them, Monday first as a week is shown. */
export const weekDays = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"] as const;
export const maximumTriggers = 8;
export const maximumNameLength = 120;
export const maximumPromptLength = 32768;
export const maximumCommandLength = 2048;
export const maximumFolderLength = 1024;
export const maximumLabelLength = 128;

const typeLabels: Readonly<Record<TriggerType, MessageKey>> = {
  hourly: "Hourly", daily: "Daily", weekly: "Weekly", cron: "Cron", issue: "Issue", pull_request: "Pull request", jira: "Jira issue", command: "Command",
  jira_version: "Jira version", jira_query: "Jira query", slack: "Slack", incident_io: "incident.io", webhook: "Webhook",
};
const typeIcons: Readonly<Record<TriggerType, IconName>> = {
  hourly: "repeat", daily: "sun", weekly: "calendar", cron: "terminal", issue: "issueOpen", pull_request: "pullRequest", jira: "list", command: "tool",
  jira_version: "tag", jira_query: "filter", slack: "chat", incident_io: "warning", webhook: "remote",
};

/**
 * Whether a type is the one of a trigger of a source: of CodeAlta (`project`, `automation`) or of a plugin
 * (`<prefix>/<name>`). Its events and its settings are in `source`.
 */
export const isSourceType = (type: string): boolean => type === "project" || type === "automation" || /^[a-z0-9][a-z0-9._-]*\/[a-z][a-z0-9_]*$/.test(type);

export const triggerLabel = (type: string): MessageKey => type === "try" ? "Try" : type === "project" ? "Project" : type === "automation" ? "Automation"
  : isSourceType(type) ? "Plugin trigger" : typeLabels[type as TriggerType] ?? "Manual";
/** The icon of what starts an automation: of its first trigger, or the one of a run by hand. */
export const triggerIcon = (type: string | undefined): IconName => type === "project" ? "folder" : type === "automation" ? "workflow" : type && isSourceType(type) ? "plugin"
  : type && type in typeIcons ? typeIcons[type as TriggerType] : "hand";
/** The color of a kind of trigger, one of the tones of the application. */
export function triggerTone(type: string | undefined): string {
  switch (type) {
    case "project": return "green";
    case "automation": return "purple";
    case "hourly": return "azure";
    case "daily": return "gold";
    case "weekly": return "purple";
    case "cron": return "teal";
    case "issue": return "green";
    case "pull_request": return "orange";
    case "jira": return "blue";
    case "command": return "cyan";
    // The two of Jira beside the one of its issues; there are fewer tones than kinds of triggers.
    case "jira_version": return "cadet";
    case "jira_query": return "blue";
    case "slack": return "yellow";
    case "incident_io": return "pink";
    case "webhook": return "teal";
    default: return type && isSourceType(type) ? "cadet" : "muted";
  }
}

/** Whether a trigger is an event of the repository of a project, or of its tracker: it needs a project. */
export const needsProject = (trigger: Readonly<{ type: string }>): boolean => trigger.type === "issue" || trigger.type === "pull_request" || trigger.type === "jira";
/** Whether a trigger is a time on the clock, as opposed to an event of the repository of a project or a command. */
export const isSchedule = (trigger: Readonly<{ type: string }>): boolean => !needsProject(trigger) && trigger.type !== "command" && !isIntegration(trigger.type) && !isSourceType(trigger.type);

/**
 * Whether an automation waits for the user before its triggers start it: it came with the configuration of its
 * project, which other people write, or its script changed, and it was not allowed here as it is now.
 */
export const waitsToBeAllowed = (item: Readonly<{ allowed: boolean; triggers: readonly unknown[] }>): boolean => !item.allowed && item.triggers.length > 0;

/** The events each trigger of another tool starts on, the default first, as the host names them. */
export const integrationEvents: Readonly<Record<IntegrationType, readonly string[]>> = {
  jira_version: ["released"], jira_query: ["matches", "updated"], slack: ["mention", "message"], incident_io: ["declared", "updated"], webhook: ["received"],
};

/** A trigger with the values a new one of its kind starts with. */
export function newTrigger(type: TriggerType): AutomationTriggerItem {
  const integration = isIntegration(type) ? {
    site: null, email: null, token: null, jiraProject: null, query: null, appToken: null, botToken: null, channel: null, match: null, apiKey: null, hook: null, secret: null,
    // Writing in another tool is something the person turns on: a new trigger only reads.
    signature: type === "webhook" ? "standard" : null, signatureHeader: null, fields: [], reply: false, threads: false,
  } : null;
  return { type, minute: 0, every: 1, at: type === "daily" || type === "weekly" ? ["09:00"] : [], days: type === "weekly" ? ["mon"] : [],
    expression: type === "cron" ? "0 9 * * 1-5" : null, event: isIntegration(type) ? integrationEvents[type][0]! : type === "jira" ? "created" : "opened", authors: "trusted",
    command: type === "command" ? "" : null, folder: null, integration, source: null };
}

/** A value of a setting of the trigger of a source, as its JSON writes it. */
export type SourceValue = string | boolean | number | readonly string[];

/** A new trigger of a source: its default event, and no setting yet. */
export function newSourceTrigger(source: Pick<AutomationTriggerTypeItem, "type" | "events">): AutomationTriggerItem {
  return { ...newTrigger("hourly"), type: source.type, event: "", source: { on: source.events[0] ? [source.events[0].id] : [], settingsJson: "{}" } };
}

/** The settings of the trigger of a source, by key; none for another trigger. */
export function sourceSettings(trigger: AutomationTriggerItem): Readonly<Record<string, SourceValue>> {
  try {
    const value: unknown = JSON.parse(trigger.source?.settingsJson || "{}");
    return typeof value === "object" && value !== null && !Array.isArray(value) ? value as Record<string, SourceValue> : {};
  } catch { return {}; }
}

/** The trigger with one setting changed; an empty value removes it. */
export function withSourceSetting(trigger: AutomationTriggerItem, key: string, value: SourceValue | null): AutomationTriggerItem {
  const settings = { ...sourceSettings(trigger) };
  if (value === null || value === "" || Array.isArray(value) && value.length === 0) delete settings[key];
  else settings[key] = value;
  return { ...trigger, source: { on: trigger.source?.on ?? [], settingsJson: JSON.stringify(settings) } };
}

/** The trigger with its events: an empty list leaves the default event of its source. */
export const withSourceEvents = (trigger: AutomationTriggerItem, on: readonly string[]): AutomationTriggerItem =>
  ({ ...trigger, source: { on: [...on], settingsJson: trigger.source?.settingsJson ?? "{}" } });

// The words of the events of the sources of CodeAlta; those of a plugin are its own.
const builtInEvents: Readonly<Record<string, Readonly<Record<string, MessageKey>>>> = {
  project: { added: "added", archived: "archived", removed: "removed" },
  automation: { completed: "completes", failed: "fails", waiting: "waits for an approval" },
};

/** The events a trigger of a source starts on, in words joined with "or". */
function sourceEvents(trigger: AutomationTriggerItem, t: Translate, source: AutomationTriggerTypeItem | undefined): string {
  const on = trigger.source?.on.length ? trigger.source.on : source?.events[0] ? [source.events[0].id] : [];
  const words = on.map(id => builtInEvents[trigger.type]?.[id] ? t(builtInEvents[trigger.type]![id]!) : source?.events.find(event => event.id === id)?.label ?? id);
  return words.length <= 1 ? words.join("") : `${words.slice(0, -1).join(", ")} ${t("or")} ${words[words.length - 1]}`;
}

/** The name of the secret a reference names (`${secret:JIRA_TOKEN}` gives `JIRA_TOKEN`), or the text when it is no reference. */
export const secretName = (reference: string | null | undefined): string => /^\$\{secret:([^}]*)\}$/.exec(reference ?? "")?.[1] ?? reference ?? "";
/** The reference of a secret by its name; null for a blank name. */
export const secretReference = (name: string): string | null => name.trim() ? `${"$"}{secret:${name.trim()}}` : null;

/** The name of a day in the language of the page, short: "Mon". */
export function dayName(day: string, locale: Locale): string {
  const index = weekDays.indexOf(day as typeof weekDays[number]);
  if (index < 0) return day;
  // The 1st of January 2024 is a Monday.
  try { return new Intl.DateTimeFormat(formatLocale(locale), { weekday: "short", timeZone: "UTC" }).format(new Date(Date.UTC(2024, 0, 1 + index))); }
  catch { return day; }
}

/**
 * How one trigger reads: "Daily at 09:00". A command is named by its start, or read whole, with the folder it
 * names, where the user reads what an automation runs before allowing it.
 */
export function describeTrigger(trigger: AutomationTriggerItem, t: Translate, locale: Locale, whole = false, sources: readonly AutomationTriggerTypeItem[] = []): string {
  const times = trigger.at.join(", ");
  if (isSourceType(trigger.type)) {
    const source = sources.find(candidate => candidate.type === trigger.type);
    const events = sourceEvents(trigger, t, source);
    const settings = sourceSettings(trigger);
    if (trigger.type === "project")
      return typeof settings["space"] === "string" ? t("When a project of {space} is {events}", { space: settings["space"], events }) : t("When a project is {events}", { events });
    if (trigger.type === "automation") return t("When another automation {events}", { events });
    return `${source?.displayName ?? trigger.type}: ${events}`;
  }

  switch (trigger.type) {
    case "hourly": {
      const minute = `:${String(trigger.minute).padStart(2, "0")}`;
      return trigger.every > 1 ? t("Every {hours} hours at {minute}", { hours: trigger.every, minute }) : t("Every hour at {minute}", { minute });
    }
    case "daily": return t("Daily at {times}", { times });
    case "weekly": {
      const days = [...trigger.days].sort((a, b) => weekDays.indexOf(a as typeof weekDays[number]) - weekDays.indexOf(b as typeof weekDays[number]));
      return t("{days} at {times}", { days: days.map(day => dayName(day, locale)).join(", "), times });
    }
    case "cron": return t("Cron {expression}", { expression: trigger.expression ?? "" });
    case "issue": {
      const label = (trigger.label ?? "").trim();
      if (trigger.event === "ready") return t("When an issue is ready for an agent (“{label}”)", { label: label || "ready-for-agent" });
      return trigger.event === "labeled"
        ? label ? t("When an issue is labeled “{label}”", { label }) : t("When an issue is labeled")
        : t("When an issue is opened");
    }
    case "pull_request": {
      const label = (trigger.label ?? "").trim();
      return trigger.event === "labeled"
        ? label ? t("When a pull request is labeled “{label}”", { label }) : t("When a pull request is labeled")
        : t(trigger.event === "updated" ? "When a pull request is updated" : "When a pull request is opened");
    }
    case "jira": return t(trigger.event === "updated" ? "When a Jira issue is updated" : "When a Jira issue is created");
    case "jira_version": return t("When a version of {project} is released", { project: trigger.integration?.jiraProject ?? "Jira" });
    case "jira_query": return t(trigger.event === "updated" ? "When an issue changes while it matches a Jira query" : "When an issue matches a Jira query");
    case "slack": return t(trigger.event === "message" ? "When a message is posted in Slack" : "When the app is mentioned in Slack");
    case "incident_io": return t(trigger.event === "updated" ? "When incident.io updates an incident" : "When incident.io declares an incident");
    case "webhook": return t("When a signed webhook arrives");
    case "command": {
      const command = (trigger.command ?? "").trim();
      const folder = (trigger.folder ?? "").trim();
      if (whole) return t("When {command} succeeds", { command }) + (folder ? ` (${t("in")} ${folder})` : "");
      return t("When {command} succeeds", { command: command.length > 60 ? `${command.slice(0, 59)}…` : command });
    }
    default: return trigger.type;
  }
}

/** How the triggers of an automation read on one line; an automation without one is run by hand. */
export function describeTriggers(triggers: readonly AutomationTriggerItem[], t: Translate, locale: Locale, sources: readonly AutomationTriggerTypeItem[] = []): string {
  return triggers.length === 0 ? t("Manual") : triggers.map(trigger => describeTrigger(trigger, t, locale, false, sources)).join(" · ");
}

export type RunTone = "running" | "ok" | "failed" | "held" | "muted";
/** How the status of a run is shown. */
export function runTone(status: string): RunTone {
  return status === "running" || status === "waiting" ? "running" : status === "completed" ? "ok" : status === "failed" ? "failed"
    : status === "held" || status === "queued" ? "held" : "muted";
}
const statusLabels: Readonly<Record<string, MessageKey>> = {
  running: "Running", waiting: "Waits for you", completed: "Completed", failed: "Failed", cancelled: "Cancelled", interrupted: "Interrupted", skipped: "Skipped",
  // A budget of its machine is reached: the run goes on once its owner continues it anyway.
  held: "Waits for Continue anyway",
  // Its machine runs as many sessions as its owner lets it: the run starts once its turn comes.
  queued: "Waits for its turn",
};
export const runStatusLabel = (status: string): MessageKey => statusLabels[status] ?? "Unknown";
/** What started a run, in words: a run by hand, or the kind of its trigger. */
export const runTriggerLabel = (trigger: string): MessageKey => trigger === "manual" ? "Manual" : triggerLabel(trigger);

/** An automation as its form holds it. */
export type AutomationForm = Readonly<{
  id: string | null; name: string; enabled: boolean; prompt: string;
  /** The script of the library it runs in place of a prompt; empty to send its prompt. */
  script: string;
  /** The arguments of its script, as the JSON text of an object; empty for none. */
  scriptArguments: string;
  /** Whether its script runs without a model, with no session. */
  withoutModel: boolean;
  /** Whether a script without a model may edit files and run commands, beside reading. */
  writes: boolean;
  /** The project it runs in; null for a chat. */
  projectId: string | null;
  space: string | null;
  /** Whether it is written in the configuration of its project rather than of the user. */
  storeInProject: boolean;
  provider: string; model: string; effort: string; agent: string; catchUp: boolean;
  /** The tier of models, or Adaptive, its sessions run on in place of a model (`quick`, `adaptive:high`); empty for a model. Only on this computer. */
  tier: string;
  /** The permission mode, the review and the sandbox of its sessions; empty (null for the review) for the defaults. */
  permissionMode: string; reviewBeforeCommit: boolean | null; sandbox: string;
  /** The options of its sessions (sub-sessions); null for the defaults. */
  options: SessionOptionsChoice | null;
  /** The paired machine it runs on (its id); null for this computer. Only an automation kept in the configuration of the user runs elsewhere. */
  runsOn: string | null;
  /** The tags of the machines it runs on (a pool), in place of `runsOn`; null when it is not a pool. */
  runsOnTags: readonly string[] | null;
  /** How many of its runs work at once on a machine; null for one. */
  maxRuns: number | null;
  /** Which of its runs tell you with a notification when they end: every run, the runs that fail, or none (empty). */
  notify: AutomationNotify;
  /** Whom it is published to on the server of its machine: `team:<id>`, `organization`, or null (absent) for the person's own. */
  publishTo?: string | null;
  /** The label for sessions every session of its runs gets, by its id or its name; empty (absent) for one of its name. */
  label?: string;
  triggers: readonly AutomationTriggerItem[];
  /** What its runs may do without a person; null for an automation that runs as before. */
  autonomy: AutomationAutonomyItem | null;
}>;

/** Which runs of an automation tell you when they end: `always`, `failures`, or none (empty). */
export type AutomationNotify = "" | "always" | "failures";
const notifyOf = (value: string | null | undefined): AutomationNotify => value === "always" || value === "failures" ? value : "";

/** The autonomy a person turns on: read only, no tool of another source allowed yet, approvals to the owner, an hour to answer. */
export const newAutonomy = (): AutomationAutonomyItem => ({ allowedTools: [], maxCallsPerHour: null, approvalTimeout: 60, onTimeout: "stop", approvers: "owner", tools: null, onCall: null });
// The tools it allows, trimmed, and the pins, bounds and preconditions of those it still allows.
function autonomyInput(autonomy: AutomationAutonomyItem): AutomationAutonomyItem {
  const allowedTools = autonomy.allowedTools.map(tool => tool.trim()).filter(Boolean);
  const tools = (autonomy.tools ?? []).filter(tool => allowedTools.includes(tool.name));
  return { ...autonomy, allowedTools, tools: tools.length > 0 ? tools : null };
}

/** What an allowed tool must be and stay within, in words: its pin, the arguments it bounds, how many preconditions; null for a tool allowed by its name alone. */
export function describeAllowedTool(tool: AutomationAllowedToolItem, t: Translate): string | null {
  const parts = [
    tool.hash || tool.version ? t(tool.version ? "pinned to {version}" : "pinned", { version: tool.version ?? "" }) : null,
    tool.bounds.length > 0 ? t("bounds on {arguments}", { arguments: tool.bounds.map(bound => bound.argument).join(", ") }) : null,
    tool.preconditions.length > 0 ? t(tool.preconditions.length === 1 ? "checks {tools} first" : "checks {tools} first", { tools: tool.preconditions.map(item => item.tool).join(", ") }) : null,
  ].filter((part): part is string => !!part);
  return parts.length > 0 ? parts.join(" · ") : null;
}

/** What the runs of an automation with autonomy do without a person, in one line. */
export const describeAutonomy = (autonomy: AutomationAutonomyItem, t: Translate): string => autonomy.allowedTools.length === 0
  ? t("Read only: it asks you before anything else than reading.")
  : t("It calls {tools} by itself; it asks you for anything else.", { tools: autonomy.allowedTools.join(", ") });
/** The names of tools a person writes, one per comma or line, without repeats. */
export const toolNames = (text: string): readonly string[] => [...new Set(text.split(/[\s,]+/).map(name => name.trim()).filter(Boolean))];

/** The form of a new automation, in a project or as a chat. */
export function emptyForm(projectId: string | null): AutomationForm {
  return { id: null, name: "", enabled: true, prompt: "", script: "", scriptArguments: "", withoutModel: false, writes: false, projectId, space: null, storeInProject: false, provider: "", model: "", effort: "", tier: "", agent: "", catchUp: false,
    permissionMode: "", reviewBeforeCommit: null, sandbox: "", options: null, runsOn: null, runsOnTags: null, maxRuns: null, notify: "", publishTo: null, triggers: [], autonomy: null };
}

/** The form of an automation that exists. */
export function formOf(item: AutomationItem): AutomationForm {
  return { id: item.id, name: item.name, enabled: item.enabled, prompt: item.prompt, script: item.script ?? "", scriptArguments: item.scriptArguments ?? "",
    withoutModel: item.scriptMode === "direct", writes: item.scriptMode === "direct" && item.scriptAccess === "write", projectId: item.projectId, space: item.space ?? null, storeInProject: item.storeProjectId !== null,
    provider: item.provider ?? "", model: item.model ?? "", effort: item.effort ?? "", tier: item.tier ?? "", agent: item.agent ?? "", catchUp: item.catchUp,
    permissionMode: item.permissionMode ?? "", reviewBeforeCommit: item.reviewBeforeCommit, sandbox: item.sandbox ?? "", options: storedSessionOptions(item.options),
    runsOn: item.runsOn ?? null, runsOnTags: item.runsOnTags ?? null, maxRuns: item.maxRuns ?? null, notify: notifyOf(item.notify), publishTo: item.publishTo ?? null, ...item.label ? { label: item.label } : {}, triggers: item.triggers,
    autonomy: item.autonomy ?? null };
}

/** The machine an automation runs on, in words: null for this computer. */
export function placementLabel(item: Pick<AutomationItem, "runsOn" | "placement"> & Partial<Pick<AutomationItem, "runsOnTags">>, t: Translate): string | null {
  if (item.runsOnTags && item.runsOnTags.length > 0) return t("On the machines with {tags}", { tags: item.runsOnTags.join(", ") });
  if (!item.runsOn) return null;
  return t("On {machine}", { machine: item.placement?.machineName ?? t("Unavailable machine") });
}

/** What keeps an automation from running on its machine as it is here: why it was not copied there; null when nothing does. */
export function placementProblem(item: Pick<AutomationItem, "placement">): string | null {
  return item.placement && item.placement.state === "failed" ? item.placement.message ?? null : null;
}

/**
 * Why an automation is not copied yet to the machine it was placed on: the machine it left may still run its copy, until
 * it takes it away or the user starts it anyway. Null when it waits for no machine.
 */
export function placementWait(item: Pick<AutomationItem, "placement">): string | null {
  return item.placement && item.placement.state === "waiting" ? item.placement.message ?? "" : null;
}

/**
 * What the sessions of an automation run with besides the defaults, one fact each, as its details list them: an
 * automation that came with a project shows them before the user allows it.
 */
export function runsWithFacts(item: AutomationItem, t: Translate, providerName: string | null = null): readonly string[] {
  const permission = item.permissionMode ? permissionModeName(item.permissionMode) : null;
  return [sessionTierLabel(item.tier, t), item.provider ? providerName ?? item.provider : null, item.model, item.effort, item.agent ? t("agent {name}", { name: item.agent }) : null,
    item.permissionMode ? `${t("Permissions")}: ${permission ? t(permission) : item.permissionMode}` : null,
    item.reviewBeforeCommit !== null ? `${t("Review before commit")}: ${t(item.reviewBeforeCommit ? "On" : "Off")}` : null,
    item.sandbox ? `${t("Sandbox")}: ${item.sandbox.toLowerCase() === notSandboxed ? t("Off") : item.sandbox}` : null,
    !sessionOptionsOf(item.options).subSessions ? `${t("Sub-sessions")}: ${t("Off")}` : null]
    .filter((fact): fact is string => !!fact);
}

/** What the form of the Agent chip of an automation shows of it. */
export function sessionSettingsOf(form: AutomationForm): SessionSettings {
  const blank = (text: string) => text.trim() || null;
  return { agentPromptId: blank(form.agent), providerId: blank(form.provider), modelId: blank(form.model), reasoningEffort: blank(form.effort),
    permissionMode: blank(form.permissionMode), reviewBeforeCommit: form.reviewBeforeCommit, sandbox: blank(form.sandbox), options: form.options,
    tier: placedElsewhere(form) ? null : blank(form.tier) };
}

/** Whether it runs on another machine, or on a pool: it then names its model, the tiers being those of this computer. */
export const placedElsewhere = (form: Pick<AutomationForm, "runsOn" | "runsOnTags" | "storeInProject">) => !form.storeInProject && !!(form.runsOn || form.runsOnTags);

/** The change of the form for what the form of its Agent chip chose: a tier gives the model, which the form then leaves to it. */
export function formSettings(settings: SessionSettings): Partial<AutomationForm> {
  const byHand = !settings.tier;
  return { agent: settings.agentPromptId ?? "", provider: byHand ? settings.providerId ?? "" : "", model: byHand ? settings.modelId ?? "" : "",
    effort: byHand ? settings.reasoningEffort ?? "" : "", tier: settings.tier ?? "",
    permissionMode: settings.permissionMode ?? "", reviewBeforeCommit: settings.reviewBeforeCommit, sandbox: settings.sandbox ?? "", options: storedSessionOptions(settings.options) };
}

/** What the form misses to be saved, as a message of the page; null when nothing. */
export function formProblem(form: AutomationForm): MessageKey | null {
  if (!form.name.trim()) return "Give the automation a name.";
  if (form.name.trim().length > maximumNameLength) return "The name is too long.";
  if (form.script.trim()) {
    if (!isScriptArguments(form.scriptArguments)) return "The arguments of the script are a JSON object.";
  } else {
    if (!form.prompt.trim()) return "Write the prompt the automation sends.";
    if (form.prompt.length > maximumPromptLength) return "The prompt is too long.";
  }
  for (const trigger of form.triggers) {
    if (needsProject(trigger) && !form.projectId) return "A trigger on issues or pull requests needs a project.";
    if ((trigger.type === "issue" || trigger.type === "pull_request") && trigger.event === "labeled" && !(trigger.label ?? "").trim()) return "Write the label to watch.";
    if ((trigger.type === "daily" || trigger.type === "weekly") && trigger.at.length === 0) return "Add a time to the trigger.";
    if (trigger.type === "weekly" && trigger.days.length === 0) return "Choose a day for the weekly trigger.";
    if (trigger.type === "cron" && !(trigger.expression ?? "").trim()) return "Write the cron expression.";
    if (trigger.type === "command" && !(trigger.command ?? "").trim()) return "Write the command of the trigger.";
    if (trigger.type === "command" && form.runsOn && !form.storeInProject) return "A command trigger runs on this computer only.";
  }
  if (form.runsOnTags && !form.storeInProject) {
    if (form.runsOnTags.length === 0) return "Choose the tags of the machines it runs on.";
    if (form.triggers.some(trigger => trigger.event === "labeled" || trigger.event === "ready")) return "Label triggers run on one machine. Choose a machine to run this automation.";
    if (form.triggers.some(trigger => !poolTakes(trigger.type))) return "Machines with tags take schedules, cron, issues, pull requests and Jira: remove the other triggers, or run it on one machine.";
  }
  // Kept with a project, a script that writes without a model names its sandbox: only your own configuration runs one without.
  if (form.script.trim() && form.withoutModel && form.writes && form.storeInProject && (!form.sandbox.trim() || form.sandbox.trim().toLowerCase() === notSandboxed))
    return "A script of a project that writes without a model runs in a sandbox: choose one in Runs with.";
  // A team or the organization runs it with the key of an account: the machine and the server check the provider it names.
  if (form.publishTo && (form.runsOn || form.runsOnTags) && !form.storeInProject && !form.provider.trim()) return "An automation of a team or of the organization names the provider it runs with.";
  return null;
}

/** The triggers the machines of a pool fire and claim by themselves: the others are bound to one machine. */
export const poolTriggerTypes: readonly string[] = ["hourly", "daily", "weekly", "cron", "issue", "pull_request", "jira", "jira_version", "jira_query"];
/** Whether the machines of a pool take a trigger. */
export const poolTakes = (type: string): boolean => poolTriggerTypes.includes(type);
/** The most tags a pool names, and the most runs of an automation at once on a machine. */
export const maximumPoolTags = 8;
export const maximumRunsAtOnce = 16;
/** Whether a text is a tag of a machine: letters, digits, -, _, . and :, at most 64. */
export const isMachineTag = (tag: string): boolean => /^[A-Za-z0-9._:-]{1,64}$/.test(tag);
/** The tags of a pool as typed: trimmed, those that are tags, once each whatever their case (as machines compare them), at most eight. */
export function poolTags(tags: readonly string[]): readonly string[] {
  const kept: string[] = [];
  for (const tag of tags.map(item => item.trim()).filter(isMachineTag))
    if (!kept.some(held => held.toLowerCase() === tag.toLowerCase())) kept.push(tag);
  return kept.slice(0, maximumPoolTags);
}

/** What is sent to the host for a form. */
export function inputOf(form: AutomationForm): AutomationInput {
  const tier = placedElsewhere(form) ? "" : form.tier.trim();
  const provider = tier ? "" : form.provider.trim();
  const model = provider ? form.model.trim() : "";
  const script = form.script.trim();
  // An automation that runs a script sends no prompt of its own.
  return { id: form.id, name: form.name.trim(), enabled: form.enabled, prompt: script ? "" : form.prompt, script: script || null,
    scriptArguments: script ? form.scriptArguments.trim() || null : null,
    // A script without a model runs alone: what it may do is said here, and read only otherwise.
    scriptMode: script && form.withoutModel ? "direct" : null, scriptAccess: script && form.withoutModel && form.writes ? "write" : null, projectId: form.projectId, space: form.storeInProject ? null : form.space,
    provider: provider || null, model: model || null, effort: model && form.effort ? form.effort : null, tier: tier || null, agent: form.agent.trim() || null,
    permissionMode: form.permissionMode.trim() || null, reviewBeforeCommit: form.reviewBeforeCommit, sandbox: form.sandbox.trim() || null,
    options: storedSessionOptions(form.options),
    // The configuration of a project runs its automations on the machines that have it.
    runsOn: form.storeInProject || form.runsOnTags ? null : form.runsOn,
    runsOnTags: form.storeInProject || !form.runsOnTags || form.runsOnTags.length === 0 ? null : [...form.runsOnTags],
    maxRuns: form.maxRuns && form.maxRuns > 1 ? form.maxRuns : null,
    // A run placed on another machine ends there: only the runs of this computer notify.
    notify: placedElsewhere(form) ? null : form.notify || null,
    // Its runs get a label of its name unless it names one.
    ...form.label?.trim() ? { label: form.label.trim() } : {},
    // Published to a team or the organization of the machine it runs on; on this computer it stays the person's.
    publishTo: form.storeInProject || !(form.runsOn || form.runsOnTags) ? null : form.publishTo ?? null,
    autonomy: form.autonomy ? autonomyInput(form.autonomy) : null,
    // An automation that is run by hand misses nothing.
    catchUp: form.catchUp && form.triggers.length > 0,
    triggers: form.triggers.map(trigger => {
      const { label: rawLabel, ...rest } = trigger;
      const label = (trigger.type === "issue" && (trigger.event === "labeled" || trigger.event === "ready") || trigger.type === "pull_request" && trigger.event === "labeled") ? (rawLabel ?? "").trim() : "";
      return { ...rest, at: [...trigger.at].sort(), expression: trigger.type === "cron" ? (trigger.expression ?? "").trim() : null,
        command: trigger.type === "command" ? (trigger.command ?? "").trim() : null, folder: trigger.type === "command" ? (trigger.folder ?? "").trim() || null : null,
        ...(label ? { label } : {}) };
    }) };
}

export type AutomationScope = "all" | "chats" | "projects";
/** The automations a search and a scope keep, in the order of the host. */
export function filterAutomations(items: readonly AutomationItem[], query: string, scope: AutomationScope): readonly AutomationItem[] {
  const words = query.trim().toLowerCase().split(/\s+/).filter(Boolean);
  return items.filter(item => (scope === "all" || (scope === "chats") === (item.projectId === null && !item.projectFolder))
    && words.every(word => `${item.name}\n${item.projectName ?? ""}\n${item.prompt}\n${item.script ?? ""}`.toLowerCase().includes(word)));
}

/** Whether the text is the arguments of a script: empty, or the JSON text of an object. */
export function isScriptArguments(text: string): boolean {
  if (!text.trim()) return true;
  try {
    const value: unknown = JSON.parse(text);
    return typeof value === "object" && value !== null && !Array.isArray(value);
  } catch {
    return false;
  }
}

/** The arguments a script is shown with in a form: the JSON of an object with its required parameters, empty ones, omitting the trigger-supplied `event`. */
export function scriptArgumentsTemplate(parameters: readonly Readonly<{ name: string; type: string | null; required: boolean }>[]): string {
  const required = parameters.filter(parameter => parameter.required && parameter.name !== "event");
  if (required.length === 0) return "";
  const empty = (type: string | null): unknown => type === "string" ? "" : type === "number" || type === "integer" ? 0 : type === "boolean" ? false
    : type === "array" ? [] : type === "object" ? {} : null;
  return JSON.stringify(Object.fromEntries(required.map(parameter => [parameter.name, empty(parameter.type)])), null, 2);
}

/** Where a time falls between two others, from 0 to 1. */
export function timelinePosition(at: string, from: number, to: number): number {
  const time = new Date(at).getTime();
  return !Number.isFinite(time) || to <= from ? 0 : Math.min(1, Math.max(0, (time - from) / (to - from)));
}

export type TimelineRow = Readonly<{ automationId: string; times: readonly string[]; dense: boolean }>;
/** From how many times in the day an automation is shown as running all along. */
export const denseTimeline = 24;
/** The times to come by automation, in the order each automation first comes. */
export function timelineRows(upcoming: readonly Readonly<{ automationId: string; at: string }>[]): readonly TimelineRow[] {
  const rows = new Map<string, string[]>();
  for (const time of upcoming) rows.set(time.automationId, [...rows.get(time.automationId) ?? [], time.at]);
  return [...rows].map(([automationId, times]) => ({ automationId, times, dense: times.length >= denseTimeline }));
}

/** The runs whose session the page can open: the session still exists. */
export function openableRun(run: AutomationRunItem, sessions: ReadonlySet<string>): boolean {
  return run.sessionId !== null && sessions.has(run.sessionId);
}

/**
 * What the line above a session started by an automation says: the automation, while it exists, and what started
 * this run, while the run is among the ones the page knows.
 */
export function sessionOrigin(sessionId: string, automationId: string, items: readonly AutomationItem[], runs: readonly AutomationRunItem[], t: Translate):
  Readonly<{ id: string | null; name: string | null; summary: string | null }> {
  const automation = items.find(item => item.id === automationId);
  if (!automation) return { id: null, name: null, summary: null };
  const run = runs.find(candidate => candidate.sessionId === sessionId);
  return { id: automation.id, name: automation.name, summary: run ? [t(runTriggerLabel(run.trigger)), run.detail].filter(Boolean).join(" · ") : null };
}

export type AutomationTemplate = Readonly<{
  key: string; icon: IconName; tone: string; name: MessageKey; description: MessageKey;
  /** Written in English, like the prompts of the application: the user edits it in the language of their choice. */
  prompt: string;
  /** The script of the library it runs in place of its prompt, with its arguments as JSON; none for a prompt. */
  script?: string;
  scriptArguments?: string;
  triggers: readonly AutomationTriggerItem[];
  /** Whether it only makes sense in the repository of a project. */
  project: boolean;
}>;

const daily = (time: string): AutomationTriggerItem => ({ ...newTrigger("daily"), at: [time] });
const weekly = (day: string, time: string): AutomationTriggerItem => ({ ...newTrigger("weekly"), days: [day], at: [time] });

/** What a new automation can start from. The prompts are written for a session that starts with nothing else. */
export const automationTemplates: readonly AutomationTemplate[] = [
  { key: "issue-triage", icon: "issueOpen", tone: "green", name: "Issue triage", description: "Label, de-duplicate and prioritize the issues of the last day.", project: true,
    triggers: [daily("09:00")], prompt: "Review the issues opened or updated in this repository since yesterday. For each one, say what it is about, whether it duplicates another issue, how severe it is and which area of the code it concerns. Finish with a short prioritized list. Do not change any issue: report only." },
  { key: "first-response", icon: "ask", tone: "teal", name: "New issue first look", description: "Look into each new issue when it is opened.", project: true,
    triggers: [newTrigger("issue")], prompt: "A new issue was opened in this repository: it is named below. Read it, find the code it is about and say whether you can reproduce or confirm it. Report what you found and what a fix would involve. Do not push anything and do not comment on the issue." },
  { key: "pr-review", icon: "pullRequest", tone: "orange", name: "Pull request review", description: "Review each pull request when it is opened.", project: true,
    triggers: [newTrigger("pull_request")], prompt: "A pull request was opened in this repository: it is named below. Fetch it, read the change and review it: correctness first, then tests, then clarity. Report your findings ordered by importance, with the file and line of each one. Do not push anything and do not comment on the pull request." },
  // The sample script reads the number of the pull request from what started the run.
  { key: "pr-review-script", icon: "workflow", tone: "orange", name: "Pull request review in parallel", description: "Run the review-pr script on each pull request: one session per angle, then one merged review.",
    project: true, triggers: [newTrigger("pull_request")], prompt: "", script: "review-pr" },
  { key: "changelog", icon: "notes", tone: "purple", name: "Changelog draft", description: "Draft the changelog of the week from the merged work.", project: true,
    triggers: [weekly("fri", "16:00")], prompt: "Draft the changelog of the last seven days of this repository from its commits and merged pull requests. Group the entries under Added, Changed and Fixed, one line each, written for a user of the project. Report the draft: do not edit any file." },
  { key: "test-health", icon: "checked", tone: "azure", name: "Test health", description: "Run the tests every morning and report what fails.", project: true,
    triggers: [daily("07:30")], prompt: "Build this repository and run its tests. Report the tests that fail with the reason of each failure and the change that most likely caused it. Do not fix anything: report only." },
  { key: "dependencies", icon: "plugin", tone: "gold", name: "Dependency review", description: "List the dependencies that have a newer version.", project: true,
    triggers: [weekly("mon", "09:00")], prompt: "List the dependencies of this repository that have a newer version, with their current and latest versions and what changed between them. Point out the updates that fix a security issue and the ones that break compatibility. Do not update anything: report only." },
  { key: "repo-audit", icon: "search", tone: "muted", name: "Repository audit", description: "Look for dead code, stale documentation and missing tests.", project: true,
    triggers: [], prompt: "Audit this repository: look for dead code, documentation that no longer matches the code, and code without tests. Report the ten findings that matter most, each with the file it is in and what to do about it. Do not change any file." },
  { key: "daily-brief", icon: "chat", tone: "teal", name: "Daily brief", description: "A chat that summarizes what your projects did yesterday.", project: false,
    triggers: [daily("08:30")], prompt: "List my CodeAlta projects and their sessions with the alta command, and summarize what happened in them since yesterday: what was finished, what is still running and what needs my attention. Keep it to a short list." },
];
