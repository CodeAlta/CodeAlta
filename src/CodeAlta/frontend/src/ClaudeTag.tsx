import { Tag } from "@blueprintjs/core";
import { BrandIcon } from "./BrandIcon";
import { useShellLanguage } from "./shellLanguage";

/** Says that something comes from the layout of Claude Code: a skill or a subagent CodeAlta reads where Claude Code keeps them (`.claude`, `~/.claude`). */
export function ClaudeTag({ title }: { title?: string }) {
  const { t } = useShellLanguage();
  return <Tag minimal round className="claude-tag" icon={<BrandIcon name="claudecode" size={12} />} title={title ?? t("From the Claude Code layout")}>Claude</Tag>;
}

/** The scopes of agent prompts that are subagents of Claude Code, as the host names them. */
export const claudePromptScope = (scope: string) => scope === "ClaudeProject" || scope === "ClaudeGlobal";

/** The sources of skills that are folders of Claude Code, as the host names them. */
export const claudeSkillSource = (source: string) => source === "ProjectClaude" || source === "UserClaude";
