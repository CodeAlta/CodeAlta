import { createContext, useContext, useEffect, useState } from "react";
import { Button, Menu, MenuItem, PopoverNext } from "@blueprintjs/core";
import { AppIcon, artifactIconName } from "../AppIcon";
import { PluginIcon } from "../pluginButtons/PluginIcon";
import { useShellLanguage } from "../shellLanguage";

/** An input slot declared by an artifact type (optional by default unless `required` is true). */
export type ArtifactInputSlotCard = Readonly<{
  slot: string;
  displayName: string;
  description?: string | null;
  required: boolean;
  maxCount: number;
  acceptedProtocols: readonly string[];
}>;

/** A type of artifact a running plugin brings, as the choice beside the prompt shows it. */
export type ArtifactTypeCard = Readonly<{
  id: string;
  name: string;
  description: string;
  icon?: string | null;
  color?: string | null;
  command: string;
  skill?: string | null;
  agentPrompt?: string | null;
  offeredProtocols?: readonly string[] | null;
  inputSlots?: readonly ArtifactInputSlotCard[] | null;
}>;

/** Gives the types of artifact of a project (by its folder), or those every project uses; none when the host cannot say. */
export type ArtifactTypesSource = (projectPath: string | null) => Promise<readonly ArtifactTypeCard[]>;

/** The types of artifact of the window: absent where no host lists them (a session of another machine, a window without a host). */
export const ArtifactTypesContext = createContext<ArtifactTypesSource | null>(null);

/**
 * What choosing a type writes in the prompt: the call of the skill of the type (`/artifact-page`), which the host gives
 * to the model when the prompt is sent, as for any skill the person names. A type without a skill is named in words.
 * Nothing is created by the choice: the person says what they want, and the agent makes the artifact.
 */
export function artifactTypeCall(type: ArtifactTypeCard): Readonly<{ skill: string } | { text: string }> | null {
  // Only what the host checked goes in the prompt: the name of a skill, or the id of a type. The name a plugin shows
  // its type under is words of the plugin, which stay in the menu.
  if (type.skill) return /^[a-z0-9]+(?:-[a-z0-9]+)*$/u.test(type.skill) ? { skill: `/${type.skill}` } : null;
  return /^[a-z0-9]+(?:-[a-z0-9]+)*(?:\.[a-z0-9]+(?:-[a-z0-9]+)*)?$/u.test(type.id) ? { text: `Create an artifact of type \`${type.id}\`: ` } : null;
}

/**
 * The choice of a type of artifact beside the prompt: each type the running plugins bring, with its icon, its color,
 * its name and what it is. Choosing one starts the prompt for an artifact of that type.
 */
export function ArtifactTypeChoice({ projectPath, disabled, onSkill, onText }: {
  /** The folder of the project of the session; null for a session of no project. */
  projectPath: string | null;
  disabled?: boolean;
  /** Writes the call of a skill (`/name`) at the caret of the prompt; false when it could not (the prompt names no skill here). */
  onSkill: (call: string) => boolean;
  /** Writes plain text at the caret of the prompt. */
  onText: (text: string) => void;
}) {
  const { t } = useShellLanguage();
  const source = useContext(ArtifactTypesContext);
  const [open, setOpen] = useState(false);
  const [types, setTypes] = useState<readonly ArtifactTypeCard[] | null>(null);
  // Read when the choice opens: a plugin loaded since then brings its types, and those of another project are not shown meanwhile.
  useEffect(() => {
    setTypes(null);
    if (!open || !source) return;
    let current = true;
    void source(projectPath).then(listed => { if (current) setTypes(listed); }, () => { if (current) setTypes([]); });
    return () => { current = false; };
  }, [open, source, projectPath]);
  // A prompt that takes nothing now (it is being sent, or edited in its large window) closes the choice.
  useEffect(() => { if (disabled) setOpen(false); }, [disabled]);
  if (!source) return null;
  const choose = (type: ArtifactTypeCard) => {
    if (disabled) return;
    const call = artifactTypeCall(type);
    if (!call) return;
    if ("skill" in call) onSkill(call.skill); else onText(call.text);
  };
  return <PopoverNext isOpen={open && !disabled} onInteraction={next => setOpen(next && !disabled)} placement="top-start" arrow={false}
    content={<Menu className="artifact-type-choice" aria-label={t("New artifact")}>
      {types === null ? <MenuItem disabled text={t("Loading…")} />
        : types.length === 0 ? <MenuItem disabled text={t("No type of artifact is available here.")} />
        : types.map(type => <MenuItem key={type.id} multiline
          icon={<span style={type.color ? { color: type.color } : undefined}><PluginIcon icon={type.icon ?? artifactIconName} size={16} /></span>}
          text={<><strong>{type.name}</strong><span className="artifact-type-choice-description">{type.description}</span></>} label={`/${type.command}`}
          onClick={() => choose(type)} />)}
    </Menu>}>
    <Button variant="minimal" icon={<AppIcon name="artifact" size={16} />} disabled={disabled} aria-haspopup="menu" aria-expanded={open}
      title={t("Start an artifact: choose its type")}>{t("New artifact")}</Button>
  </PopoverNext>;
}
