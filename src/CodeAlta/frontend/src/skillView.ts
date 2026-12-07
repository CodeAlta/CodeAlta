// What the Skills page of Settings shows of the skills the host lists: where each comes from, the counts of its overview,
// the filters, and the order and the groups of the list. Nothing here draws: `skillProvenance.tsx` and `SkillSettings.tsx` do.
import type { SkillsEntry, SkillsMcpEntry, SkillsMcpServer } from "#neoastra";

/** Where the local skills come from, in the order the page lists them. */
export const localSkillOrigins = ["project", "user", "claude", "copilot", "plugin", "builtin"] as const;
export type LocalSkillOrigin = typeof localSkillOrigins[number];

/** Where a skill comes from: a group of the list and a choice of its filter. The MCP servers come last. */
export const skillOrigins = [...localSkillOrigins, "mcp"] as const;
export type SkillOrigin = typeof skillOrigins[number];

/** The sources of the host that each origin holds: what the bulk switches send for a filter by origin. */
const sourcesByOrigin: Readonly<Record<LocalSkillOrigin, readonly string[]>> = Object.freeze({
  project: ["ProjectAlta", "ProjectCommon", "ProjectFolder"],
  user: ["UserAlta", "UserCommon", "UserFolder", "SpaceFolder"],
  claude: ["ProjectClaude", "UserClaude"],
  copilot: ["ProjectCopilot", "UserCopilot"],
  plugin: ["Plugin"],
  builtin: ["Builtin"],
});

/** The sources of the host that an origin holds. */
export const originSources = (origin: LocalSkillOrigin): readonly string[] => sourcesByOrigin[origin];

/** The origin of a source of the host; a source this page does not know is listed with the plugins, as its tag says. */
export function skillOrigin(source: string): LocalSkillOrigin {
  return localSkillOrigins.find(origin => sourcesByOrigin[origin].includes(source)) ?? "plugin";
}

/** The tool whose layout a skill folder follows, which its icon shows. */
export type SkillLayout = "alta" | "agents" | "claude" | "copilot" | "folder" | "plugin" | "builtin";

const layouts: Readonly<Record<string, Readonly<{ layout: SkillLayout; path: string | null }>>> = Object.freeze({
  ProjectAlta: { layout: "alta", path: ".alta/skills" }, UserAlta: { layout: "alta", path: "~/.alta/skills" },
  ProjectCommon: { layout: "agents", path: ".agents/skills" }, UserCommon: { layout: "agents", path: "~/.agents/skills" },
  ProjectClaude: { layout: "claude", path: ".claude/skills" }, UserClaude: { layout: "claude", path: "~/.claude/skills" },
  ProjectCopilot: { layout: "copilot", path: ".github/skills" }, UserCopilot: { layout: "copilot", path: "~/.copilot/skills" },
  ProjectFolder: { layout: "folder", path: null }, SpaceFolder: { layout: "folder", path: null }, UserFolder: { layout: "folder", path: null },
  Builtin: { layout: "builtin", path: null },
});

/** The layout of a source of the host, and the folder CodeAlta reads for it when it is always the same. */
export const skillLayout = (source: string): Readonly<{ layout: SkillLayout; path: string | null }> => layouts[source] ?? { layout: "plugin", path: null };

/** The states the list is filtered by. The host knows them by the same names (`skills.setMatchingEnabled`). */
export const skillStatuses = ["enabled", "disabled", "manual", "issues"] as const;
export type SkillStatus = typeof skillStatuses[number];

/** Whether a local skill is in a state, as the host decides it for the bulk switches. */
export function skillInStatus(skill: SkillsEntry, status: SkillStatus | "all"): boolean {
  switch (status) {
    case "enabled": return skill.enabled;
    case "disabled": return !skill.enabled;
    case "manual": return skill.disableModelInvocation;
    case "issues": return !skill.valid || skill.shadowed;
    default: return true;
  }
}

/** The text of a skill that the filter of the host reads: its name, its title and its description. */
const hostText = (skill: SkillsEntry) => `${skill.name} ${skill.title} ${skill.description}`.toLowerCase();

/** Whether a local skill has a text: in what the host reads, in the plugin or the folder it comes from, or in its source. */
export const skillMatchesText = (skill: SkillsEntry, text: string) => !text || `${hostText(skill)} ${skill.origin ?? ""} ${skill.source}`.toLowerCase().includes(text);

/**
 * Whether a text finds skills that the filter of the host would not: those found by where they come from. The bulk
 * switches then name the skills shown instead of the filter.
 */
export const textWidensHostFilter = (skills: readonly SkillsEntry[], text: string) => !!text && skills.some(skill => !hostText(skill).includes(text));

/** What the list is filtered by: a text, an origin and a state. */
export type SkillFilter = Readonly<{ text: string; origin: SkillOrigin | "all"; status: SkillStatus | "all" }>;

/** The local skills a filter keeps, in the order of the host. */
export function filterSkills(skills: readonly SkillsEntry[], filter: SkillFilter): SkillsEntry[] {
  if (filter.origin === "mcp") return [];
  const text = filter.text.trim().toLowerCase();
  return skills.filter(skill => (filter.origin === "all" || skillOrigin(skill.source) === filter.origin) && skillInStatus(skill, filter.status) && skillMatchesText(skill, text));
}

/**
 * The servers a filter keeps, each with the skills it keeps. A skill of a server is enabled or not, and nothing else:
 * the other states list none. A server that only has problems is shown when nothing is filtered.
 */
export function filterMcpServers(servers: readonly SkillsMcpServer[], filter: SkillFilter): SkillsMcpServer[] {
  if (filter.origin !== "all" && filter.origin !== "mcp" || filter.status === "manual" || filter.status === "issues") return [];
  const text = filter.text.trim().toLowerCase();
  const kept = (skill: SkillsMcpEntry) => (filter.status === "all" || skill.enabled === (filter.status === "enabled"))
    && (!text || `${skill.name} ${skill.description} ${skill.server}`.toLowerCase().includes(text));
  const unfiltered = !text && filter.status === "all";
  return servers.map(server => unfiltered ? server : { ...server, skills: server.skills.filter(kept) })
    .filter(server => server.skills.length > 0 || unfiltered && server.problems.length > 0);
}

/** The counts of the overview: every skill listed, local and of the MCP servers. */
export type SkillStats = Readonly<{
  total: number; enabled: number; disabled: number;
  /** The skills the model does not load by itself. */
  manual: number;
  /** The skills that are overridden or invalid. */
  issues: number;
  /** The skills loaded in the last 28 days. */
  used: number;
  origins: Readonly<Record<SkillOrigin, number>>;
}>;

export function skillStats(skills: readonly SkillsEntry[], mcp: readonly SkillsMcpEntry[] = []): SkillStats {
  const origins: Record<SkillOrigin, number> = { project: 0, user: 0, claude: 0, copilot: 0, plugin: 0, builtin: 0, mcp: mcp.length };
  let enabled = mcp.filter(skill => skill.enabled).length, manual = 0, issues = 0, used = 0;
  for (const skill of skills) {
    origins[skillOrigin(skill.source)]++;
    if (skill.enabled) enabled++;
    if (skillInStatus(skill, "manual")) manual++;
    if (skillInStatus(skill, "issues")) issues++;
    if (skill.recentUses > 0) used++;
  }
  const total = skills.length + mcp.length;
  return { total, enabled, disabled: total - enabled, manual, issues, used, origins };
}

/** How the list is arranged: in groups by origin, by name, or the most used first. */
export const skillArrangements = ["grouped", "name", "used"] as const;
export type SkillArrangement = typeof skillArrangements[number];

/** The skills of one origin, in the order of the host. */
export type SkillGroup = Readonly<{ origin: LocalSkillOrigin; skills: readonly SkillsEntry[]; enabled: number }>;

/** The local skills by origin, in the order of the page; an origin without a skill has no group. */
export function groupSkills(skills: readonly SkillsEntry[]): SkillGroup[] {
  const groups = new Map<LocalSkillOrigin, SkillsEntry[]>();
  for (const skill of skills) {
    const origin = skillOrigin(skill.source), group = groups.get(origin);
    if (group) group.push(skill); else groups.set(origin, [skill]);
  }
  return localSkillOrigins.filter(origin => groups.has(origin))
    .map(origin => ({ origin, skills: groups.get(origin)!, enabled: groups.get(origin)!.filter(skill => skill.enabled).length }));
}

const shownName = (skill: SkillsEntry) => skill.title || skill.name;
const byName = (left: SkillsEntry, right: SkillsEntry) => shownName(left).localeCompare(shownName(right), undefined, { sensitivity: "base", numeric: true });

/** The local skills in the order the list shows them: group after group, by name, or the most used first and then by name. */
export function arrangeSkills(skills: readonly SkillsEntry[], arrangement: SkillArrangement): SkillsEntry[] {
  if (arrangement === "grouped") return groupSkills(skills).flatMap(group => group.skills);
  return [...skills].sort(arrangement === "used" ? (left, right) => right.recentUses - left.recentUses || byName(left, right) : byName);
}

/** Where the window keeps how the list is arranged. */
export const skillArrangementKey = "codealta.desktop.skills.arrangement.v1";

/** How the list was arranged the last time; in groups the first time, and where nothing is kept. */
export function restoreSkillArrangement(read: () => string | null): SkillArrangement {
  try {
    const value = read();
    return skillArrangements.find(arrangement => arrangement === value) ?? "grouped";
  } catch { return "grouped"; }
}

/** Keeps how the list is arranged; a window that keeps nothing arranges it in groups the next time. */
export function persistSkillArrangement(write: (value: string) => void, arrangement: SkillArrangement): void {
  try { write(arrangement); } catch { /* Storage unavailable. */ }
}
