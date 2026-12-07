// Where a skill comes from, as the Skills page and the `/` picker draw it: the icon of the tool whose folder holds it,
// the words that name that folder, and the icon and the name of each origin of the list.
import { Tag } from "@blueprintjs/core";
import type { SkillsEntry } from "#neoastra";
import { AppIcon, type IconName } from "./AppIcon";
import { BrandIcon } from "./BrandIcon";
import { namedBrand } from "./brands";
import type { MessageKey } from "./localization";
import { useShellLanguage } from "./shellLanguage";
import { skillSourceLabels } from "./skillSources";
import { skillLayout, type SkillLayout, type SkillOrigin } from "./skillView";

type Translate = ReturnType<typeof useShellLanguage>["t"];

const layoutIcons: Readonly<Record<Exclude<SkillLayout, "claude" | "copilot">, IconName>> = { alta: "skill", agents: "assistant", folder: "folderInput", plugin: "plugin", builtin: "sandbox" };
const originIcons: Readonly<Record<Exclude<SkillOrigin, "claude" | "copilot">, IconName>> = { project: "folder", user: "user", plugin: "plugin", builtin: "sandbox", mcp: "server" };

/** The icon of the folder a skill is read from: the logo of Claude Code or of GitHub Copilot for their folders, a drawing for the others. */
export function SkillSourceIcon({ source, size = 16 }: { source: string; size?: number }) {
  const { layout } = skillLayout(source);
  return layout === "claude" ? <BrandIcon name="claudecode" size={size} /> : layout === "copilot" ? <BrandIcon name="githubcopilot" size={size} />
    : <AppIcon name={layoutIcons[layout]} size={size} />;
}

/** The icon of an origin of the list, in its group heading and in its filter. */
export function SkillOriginIcon({ origin, size = 14 }: { origin: SkillOrigin; size?: number }) {
  return origin === "claude" ? <BrandIcon name="claudecode" size={size} /> : origin === "copilot" ? <BrandIcon name="githubcopilot" size={size} />
    : <AppIcon name={originIcons[origin]} size={size} />;
}

/** The logo of the brand an MCP server is named after, as the MCP servers page draws it; a server otherwise. */
export function McpServerIcon({ server, size = 16 }: { server: string; size?: number }) {
  const brand = namedBrand(server);
  return brand ? <BrandIcon name={brand} size={size} /> : <AppIcon name="server" size={size} />;
}

/** The name of an origin: the products keep their names, the others are said in the language of the window. */
export function skillOriginName(t: Translate, origin: SkillOrigin): string {
  switch (origin) {
    case "project": return t("Project");
    case "user": return t("User");
    case "claude": return "Claude Code";
    case "copilot": return "GitHub Copilot";
    case "plugin": return t("Plugins");
    case "builtin": return t("Built-in");
    default: return "MCP";
  }
}

/** Whose a skill is, as its row says it: the project, the user, a space, the plugin that brings it. */
export const skillScopeLabel = (skill: Pick<SkillsEntry, "source" | "scope">): MessageKey => skill.scope === "Inherited" ? "Inherited" : skillSourceLabels[skill.source] ?? "Plugin";

/** The sentence that says where a skill is read from, with its folder: the tooltip of its icon. */
export function skillSourceTitle(t: Translate, skill: Pick<SkillsEntry, "source" | "origin">): string {
  const { layout, path } = skillLayout(skill.source);
  switch (layout) {
    case "folder": return skill.origin ? t("Skill of an added folder: {path}", { path: skill.origin }) : t("Skill of an added folder");
    case "plugin": return skill.origin ? t("Skill of the plugin {name}", { name: skill.origin }) : t("Skill of a plugin");
    case "builtin": return t("Skill that ships with CodeAlta");
    default: return t(skill.source.startsWith("Project") ? "Skill of the project, read from {path}" : "Skill of the user, read from {path}", { path: path ?? "" });
  }
}

/** What holds a skill and whose it is, in a few words: `Claude Code · Project`, `Plugin · commits`, `Built-in`. */
export function skillProvenanceLabel(t: Translate, skill: Pick<SkillsEntry, "source" | "scope" | "origin">): string {
  const scope = t(skillScopeLabel(skill));
  switch (skillLayout(skill.source).layout) {
    case "alta": return `CodeAlta · ${scope}`;
    case "agents": return `.agents · ${scope}`;
    case "claude": return `Claude Code · ${scope}`;
    case "copilot": return `GitHub Copilot · ${scope}`;
    case "folder": return `${t("Added folder")} · ${scope}`;
    case "builtin": return t("Built-in");
    default: return skill.origin ? `${scope} · ${skill.origin}` : scope;
  }
}

/** The tag of the details of a skill: the icon of its folder, what holds it and whose it is; its tooltip names the folder. */
export function SkillProvenanceTag({ skill }: { skill: Pick<SkillsEntry, "source" | "scope" | "origin"> }) {
  const { t } = useShellLanguage();
  return <Tag minimal round className="skill-provenance-tag" data-skill-layout={skillLayout(skill.source).layout} icon={<SkillSourceIcon source={skill.source} size={12} />}
    title={skillSourceTitle(t, skill)}>{skillProvenanceLabel(t, skill)}</Tag>;
}
