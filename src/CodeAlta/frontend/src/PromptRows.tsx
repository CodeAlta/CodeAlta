import { Button, Card, Tag } from "@blueprintjs/core";
import type { AgentPromptEntry } from "#neoastra";
import { AppIcon } from "./AppIcon";
import type { MessageKey } from "./localization";
import { inheritedPromptScope, PromptTags } from "./PromptTags";
import { scopedKey } from "./settingsEditing";
import { useShellLanguage } from "./shellLanguage";
import { ResourceSpaceChip, type ResourceSpaces } from "./spaces/SpaceChips";

/** Whether an agent prompt has spaces of its own: one of a project follows the spaces of its project. */
export const promptHasSpaces = (entry: Pick<AgentPromptEntry, "kind" | "scope">) =>
  entry.kind === "Agent" && !inheritedPromptScope(entry.scope) && entry.scope !== "Project" && entry.scope !== "CopilotProject" && entry.scope !== "ClaudeProject";

/** Stable list identity of a prompt: its kind, where it is kept and its id. */
export const promptIdentity = (entry: Pick<AgentPromptEntry, "kind" | "scope" | "id">) => scopedKey(`${entry.kind}:${entry.scope}`, entry.id);
const identity = promptIdentity;

/**
 * The prompts of one kind in the list of the page. A row opens the form of its prompt, and its button opens the file
 * of the prompt in the code editor: to be edited, or to be read for a prompt that ships with CodeAlta.
 */
export function PromptRows({ prompts, title, setting, selected, disabled = false, onSelect, onOpen, spaceScope = null }: {
  prompts: readonly AgentPromptEntry[]; title: MessageKey; setting?: string; selected: string | null; disabled?: boolean;
  /** The spaces of the agent prompts of the user, which each row shows and changes; null with the default space alone. */
  spaceScope?: ResourceSpaces;
  onSelect: (prompt: AgentPromptEntry) => void;
  /** Opens the file of a prompt in the code editor; without it the rows have no button. */
  onOpen?: (prompt: AgentPromptEntry) => void;
}) {
  const { t } = useShellLanguage();
  if (prompts.length === 0) return null;
  return <>
    <h3 className="settings-editor-group" data-setting={setting}>{t(title)}</h3>
    {prompts.map(prompt => { const id = identity(prompt), name = prompt.name || prompt.id, view = prompt.scope === "BuiltIn" || inheritedPromptScope(prompt.scope);
      return <Card key={id} interactive selected={selected === id} aria-current={selected === id ? "true" : undefined}
        onClick={event => { if (!(event.target as HTMLElement).closest(".bp6-button")) onSelect(prompt); }}>
        <span className="settings-editor-name"><strong>{name}</strong><small>{prompt.description || prompt.id}</small></span>
        <PromptTags prompt={prompt}>
          {prompt.isAbstract && <Tag minimal>abstract</Tag>}
          {prompt.targets?.map(target => <Tag minimal key={target}>target: {target}</Tag>)}
          {prompt.skills?.map(skill => <Tag minimal key={skill}>skill: {skill}</Tag>)}
          {prompt.inherits?.length > 0 && <Tag minimal round className="prompt-inherits-tag" icon={<AppIcon name="inherit" size={12} />}
            title={t("Inherits {names}", { names: prompt.inherits.join(", ") })} aria-label={t("Inherits {names}", { names: prompt.inherits.join(", ") })}>{prompt.inherits.length}</Tag>}
          {promptHasSpaces(prompt) && <ResourceSpaceChip scope={spaceScope} kind="prompt" resourceKey={prompt.id} name={name} disabled={disabled} />}
          {onOpen && <Button variant="minimal" size="small" icon={<AppIcon name="code" size={15} />} disabled={disabled}
            aria-label={view ? `${t("Open in the code editor")}: ${name}` : t("Edit {name}", { name })} title={t(view ? "Open in the code editor" : "Edit in the code editor")}
            onClick={() => onOpen(prompt)} />}
        </PromptTags>
      </Card>; })}
  </>;
}
