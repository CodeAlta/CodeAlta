// The form of a scoped appearance (a space, a project): each property inherits from the scope above unless it is set
// here. Shared by the page of a space and the popover of a project.
import { createContext, type ReactNode } from "react";
import { Button, Checkbox, HTMLSelect } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { colorSchemes, customSchemeIdOf } from "../colorSchemes";
import type { MessageKey } from "../localization";
import { MeasuredSlider } from "../MeasuredSlider";
import { useShellLanguage } from "../shellLanguage";
import type { ScenePickerTarget } from "./ScenePickerWindow";
import { sceneScopeLabels } from "./SceneSettingsCard";
import { defaultDarkPromptOpacity, defaultDarkTimelineOpacity, maximumOpacity, minimumPromptOpacity, minimumTimelineOpacity, sceneNone, type Scene, type ScopedAppearance } from "./sceneTypes";
import type { SceneContext, ScenesHub } from "./scenesHub";

/** The hub of the window, for the pages that show scoped appearance; null in a window without scenes. */
export const ScenesHubContext = createContext<ScenesHub | null>(null);
/** Opens the picker for a scope; null where it cannot be opened. */
export type ScenePickerOpener = (request: Readonly<{ target: ScenePickerTarget; context: SceneContext; spaceName?: string | null; projectName?: string | null }>) => void;
export const ScenePickerOpenerContext = createContext<ScenePickerOpener | null>(null);

const inherit = "";
const triState = (value: boolean | null) => value === null ? inherit : value ? "on" : "off";
const fromTriState = (value: string): boolean | null => value === inherit ? null : value === "on";

export function ScopedAppearanceForm({ id, value, scenes, disabled, onChange, onChoose, withOpacity = true, inheritsFrom, children }: {
  id: string;
  value: ScopedAppearance;
  /** The scenes the scope can name. */
  scenes: readonly Scene[];
  disabled: boolean;
  onChange: (next: ScopedAppearance) => void;
  /** Opens the picker for this scope; absent where it cannot be opened. */
  onChoose?: () => void;
  withOpacity?: boolean;
  /** What "Inherit" means here: the scope above. */
  inheritsFrom: MessageKey;
  children?: ReactNode;
}) {
  const { t } = useShellLanguage();
  const set = <K extends keyof ScopedAppearance>(property: K, next: ScopedAppearance[K]) => onChange({ ...value, [property]: next });
  const sceneValue = value.scene ?? inherit;
  const known = value.scene === null || value.scene === sceneNone || scenes.some(scene => scene.ref === value.scene);
  const scheme = value.colorScheme ?? inherit;
  const customScheme = value.colorScheme !== null && customSchemeIdOf(value.colorScheme) !== null ? value.colorScheme : null;
  const inheritLabel = `${t("Inherit")} (${t(inheritsFrom)})`;
  const opacity = (property: "timelineOpacity" | "promptOpacity", label: MessageKey, minimum: number, fallback: number) => {
    const current = value[property];
    return <div className="scene-scope-row">
      <span>{t(label)}</span>
      <div className="scene-opacity-field">
        <Checkbox id={`${id}-${property}-inherit`} className="settings-checkbox" checked={current === null} disabled={disabled} label={t("Inherit")}
          onChange={event => set(property, event.currentTarget.checked ? null : fallback)} />
        <MeasuredSlider className="scene-opacity-slider" min={minimum} max={maximumOpacity} stepSize={1} labelStepSize={maximumOpacity - minimum} labelRenderer={false}
          value={current ?? fallback} disabled={disabled || current === null} onChange={next => { if (next !== current) set(property, next); }} handleHtmlProps={{ "aria-label": t(label) }} />
        <output>{current === null ? "—" : `${current}%`}</output>
      </div>
    </div>;
  };
  return <div className="scene-scope-form">
    <div className="scene-scope-row">
      <label htmlFor={`${id}-scene`}>{t("Scene")}</label>
      <span className="scene-settings-actions">
        <HTMLSelect id={`${id}-scene`} value={known ? sceneValue : value.scene!} disabled={disabled} onChange={event => set("scene", event.currentTarget.value === inherit ? null : event.currentTarget.value)}>
          <option value={inherit}>{inheritLabel}</option>
          <option value={sceneNone}>{t("None")}</option>
          {!known && value.scene && <option value={value.scene}>{value.scene}</option>}
          {scenes.map(scene => <option key={scene.ref} value={scene.ref}>{scene.name} · {t(sceneScopeLabels[scene.scope])}</option>)}
        </HTMLSelect>
        {onChoose && <Button icon={<AppIcon name="images" size={15} />} disabled={disabled} aria-haspopup="dialog" onClick={onChoose}>{t("Choose…")}</Button>}
      </span>
    </div>
    <div className="scene-scope-row">
      <label htmlFor={`${id}-match`}>{t("Match scene theme")}</label>
      <HTMLSelect id={`${id}-match`} value={triState(value.matchSceneTheme)} disabled={disabled} onChange={event => set("matchSceneTheme", fromTriState(event.currentTarget.value))}>
        <option value={inherit}>{inheritLabel}</option><option value="on">{t("On")}</option><option value="off">{t("Off")}</option>
      </HTMLSelect>
    </div>
    <div className="scene-scope-row">
      <label htmlFor={`${id}-theme`}>{t("Theme")}</label>
      <HTMLSelect id={`${id}-theme`} value={value.theme ?? inherit} disabled={disabled} onChange={event => set("theme", event.currentTarget.value === inherit ? null : event.currentTarget.value as ScopedAppearance["theme"])}>
        <option value={inherit}>{inheritLabel}</option><option value="dark">{t("Dark")}</option><option value="light">{t("Light")}</option><option value="system">{t("Auto")}</option>
      </HTMLSelect>
    </div>
    <div className="scene-scope-row">
      <label htmlFor={`${id}-darker`}>{t("Darker dark theme")}</label>
      <HTMLSelect id={`${id}-darker`} value={triState(value.darker)} disabled={disabled || value.theme === "light"} onChange={event => set("darker", fromTriState(event.currentTarget.value))}>
        <option value={inherit}>{inheritLabel}</option><option value="on">{t("On")}</option><option value="off">{t("Off")}</option>
      </HTMLSelect>
    </div>
    <div className="scene-scope-row">
      <label htmlFor={`${id}-scheme`}>{t("Color scheme")}</label>
      <HTMLSelect id={`${id}-scheme`} value={scheme} disabled={disabled} onChange={event => set("colorScheme", event.currentTarget.value === inherit ? null : event.currentTarget.value)}>
        <option value={inherit}>{inheritLabel}</option>
        {customScheme && <option value={customScheme}>{customScheme.slice("custom:".length)}</option>}
        {colorSchemes.map(item => <option key={item.id} value={item.id}>{item.name}</option>)}
      </HTMLSelect>
    </div>
    {withOpacity && opacity("timelineOpacity", "Timeline surface opacity", minimumTimelineOpacity, defaultDarkTimelineOpacity)}
    {withOpacity && opacity("promptOpacity", "Prompt surface opacity", minimumPromptOpacity, defaultDarkPromptOpacity)}
    {children}
  </div>;
}

/** The values a scoped appearance sets, each named, for the status of a section or the review of a repository. */
export function describeAppearance(value: ScopedAppearance, t: (key: MessageKey, parameters?: Readonly<Record<string, string | number>>) => string): readonly Readonly<{ label: string; value: string }>[] {
  const parts: { label: string; value: string }[] = [];
  if (value.scene !== null) parts.push({ label: t("Scene"), value: value.scene === sceneNone ? t("None") : value.scene });
  if (value.matchSceneTheme !== null) parts.push({ label: t("Match scene theme"), value: t(value.matchSceneTheme ? "On" : "Off") });
  if (value.theme !== null) parts.push({ label: t("Theme"), value: t(value.theme === "dark" ? "Dark" : value.theme === "light" ? "Light" : "Auto") });
  if (value.darker !== null) parts.push({ label: t("Darker dark theme"), value: t(value.darker ? "On" : "Off") });
  if (value.colorScheme !== null) parts.push({ label: t("Color scheme"), value: value.colorScheme });
  if (value.timelineOpacity !== null) parts.push({ label: t("Timeline surface opacity"), value: `${value.timelineOpacity}%` });
  if (value.promptOpacity !== null) parts.push({ label: t("Prompt surface opacity"), value: `${value.promptOpacity}%` });
  return parts;
}
