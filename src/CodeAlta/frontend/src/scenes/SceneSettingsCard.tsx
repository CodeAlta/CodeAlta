// Settings › Appearance › Scene: the scene the sessions show, whether it chooses the theme, whether it animates, and how
// opaque the surfaces over it are. The global preferences live with the host; the card writes them through the hub.
import { type ReactNode } from "react";
import { Button, ButtonGroup, Switch } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { showToast } from "../appToaster";
import { MeasuredSlider } from "../MeasuredSlider";
import { SettingsField as Field } from "../SettingsField";
import { settingsFailure } from "../settingsEditing";
import { useShellLanguage } from "../shellLanguage";
import type { MessageKey } from "../localization";
import { opacityBelowReadable, themeOpacityFloor } from "./sceneResolution";
import { maximumOpacity, minimumPromptOpacity, minimumTimelineOpacity, sceneNone, sceneMotions, type EffectiveAppearance, type Scene, type SceneMotion } from "./sceneTypes";
import { type SceneContext, type ScenesHub } from "./scenesHub";
import { useScenesState } from "./useScenes";
import { sceneContextPool } from "./webglContextPool";

/** What the card needs of the window: the hub, the context of the pane in front, what it shows, and the picker. */
export type SceneSettingsProps = Readonly<{ hub: ScenesHub; context: SceneContext; effective: EffectiveAppearance; onOpenPicker: () => void }>;

export const sceneMotionLabels: Readonly<Record<SceneMotion, MessageKey>> = { auto: "Auto", on: "Play", off: "Paused" };
export const sceneScopeLabels: Readonly<Record<Scene["scope"], MessageKey>> = { builtin: "Built-in", global: "Global", space: "Space", project: "Project", skill: "Skill" };

/** The thumbnail of a scene, or the tile of none. */
export function SceneThumbnail({ scene, size, children }: { scene: Scene | null; size?: "large"; children?: ReactNode }) {
  const { t } = useShellLanguage();
  return <span className="scene-thumbnail" data-size={size} style={scene?.fill ? { background: scene.fill } : undefined}>
    {scene?.previewUrl ? <img src={scene.previewUrl} alt="" decoding="async" draggable={false} /> : !scene ? <AppIcon name="imageOff" size={18} /> : null}
    {scene && (scene.animated || !scene.trusted) && <span className="scene-thumbnail-mark">
      {scene.animated && <span title={t("Animated")}><AppIcon name="whatsNew" size={12} /></span>}
      {!scene.trusted && <span title={t("Approval required")}><AppIcon name="shield" size={12} /></span>}
    </span>}
    {children}
  </span>;
}

/** The badges of a scene: its scope, whether it animates, whether its shader waits for approval. */
export function SceneBadges({ scene, effective }: { scene: Scene | null; effective?: EffectiveAppearance }) {
  const { t } = useShellLanguage();
  if (!scene && !effective?.unresolvedRef) return null;
  return <span className="scene-badges">
    {scene && <span className="scene-badge">{t(sceneScopeLabels[scene.scope])}</span>}
    {scene?.animated && <span className="scene-badge" data-kind="accent"><AppIcon name="whatsNew" size={11} />{t("Animated")}</span>}
    {effective?.unresolvedRef?.reason === "approval_required" && <span className="scene-badge" data-kind="warning"><AppIcon name="shield" size={11} />{t("Approval required")}</span>}
    {effective?.unresolvedRef?.reason === "missing" && <span className="scene-badge" data-kind="warning"><AppIcon name="warning" size={11} />{t("Scene not found")}</span>}
    {effective?.unresolvedRef?.reason === "invalid" && <span className="scene-badge" data-kind="warning"><AppIcon name="warning" size={11} />{t("Invalid scene reference")}</span>}
  </span>;
}

export function EnableScenes({ hub }: { hub: ScenesHub }) {
  const { t } = useShellLanguage();
  return <Button onClick={() => void hub.setDisabled(false).then(reply => {
    const failure = settingsFailure(reply.status, reply.message);
    if (failure) showToast({ message: t(failure.key), intent: failure.intent });
  })}>{t("Enable scenes")}</Button>;
}

export function SceneSettingsCard({ hub, context, effective, onOpenPicker }: SceneSettingsProps) {
  const { t } = useShellLanguage();
  const hubState = useScenesState(hub);
  const state = hub.layersOf(context);
  const global = state.layers.global;
  const available = hub.available() && !hubState.scenesDisabled && state.status === "ok";
  const scene = effective.scene;
  const floor = themeOpacityFloor(effective.theme);
  const save = (request: Parameters<ScenesHub["setSelection"]>[1]) => void hub.setSelection(context, request).then(reply => {
    const failure = settingsFailure(reply.status, reply.message);
    if (failure) showToast({ message: `${t(failure.key)}${failure.detail ? ` ${failure.detail}` : ""}`, intent: failure.intent, icon: "warning-sign", timeout: 6000 });
  });
  const setMotion = (motion: SceneMotion) => { if (motion !== "off") sceneContextPool().resume(); save({ target: "global", motion }); };
  const globalSceneSet = global.scene !== sceneNone;
  const preferred = scene && (scene.appearance.preferredTheme || scene.appearance.preferredColorScheme || scene.appearance.preferredDarker !== null)
    ? [scene.appearance.preferredTheme ? t(scene.appearance.preferredTheme === "dark" ? (scene.appearance.preferredDarker ? "Darker" : "Dark") : "Light") : null, scene.appearance.preferredColorScheme].filter(Boolean).join(" · ")
    : null;
  const readability = (opacity: number) => opacityBelowReadable(effective.theme, opacity)
    ? <p className="settings-field-help scene-readability" role="status"><AppIcon name="warning" size={13} />{t("Below {percent}% the text of the cards loses contrast over a busy picture.", { percent: effective.theme === "light" ? 82 : 65 })}</p> : null;
  const slider = (setting: "appearance.scene_timeline_opacity" | "appearance.scene_prompt_opacity", label: MessageKey, minimum: number, value: number, saved: number, floorValue: number, apply: (value: number) => void) =>
    <Field setting={setting} label={t(label)} notice={<>
      {!global.customOpacity && scene && <p className="settings-field-help">{t("The scene sets {percent}%.", { percent: value })}</p>}
      {global.customOpacity && readability(saved)}</>}>
      <div className="scene-opacity-field">
        <MeasuredSlider className="scene-opacity-slider" min={minimum} max={maximumOpacity} stepSize={1} labelStepSize={maximumOpacity - minimum} labelRenderer={false}
          value={global.customOpacity ? saved : value} disabled={!available || !global.customOpacity} onChange={next => { if (next !== saved) apply(next); }} handleHtmlProps={{ "aria-label": t(label) }} />
        <output>{global.customOpacity ? saved : value}%</output>
        <Button variant="minimal" size="small" disabled={!available || !global.customOpacity || saved === floorValue} onClick={() => apply(floorValue)}>{t("Reset")}</Button>
      </div>
    </Field>;
  return <>
    <h2 id="settings-scene-title">{t("Scene")}</h2>
    <Field setting="appearance.scene" label={t("Session scene")} notice={<p className="settings-field-help">{t("A backdrop behind session tabs, with optional animation.")}</p>}>
      <div className="scene-settings-current">
        <SceneThumbnail scene={scene} />
        <div className="scene-settings-current-text">
          <strong>{scene ? scene.name : effective.unresolvedRef ? effective.unresolvedRef.ref : t("None")}</strong>
          <SceneBadges scene={scene} effective={effective} />
          {scene && effective.sceneSource !== "global" && <span className="settings-field-help">{t(sourceLabel(effective.sceneSource))}</span>}
          {scene?.description && <span className="settings-field-help">{scene.description}</span>}
        </div>
      </div>
      <div className="scene-settings-actions">
        {hubState.scenesDisabled && !hubState.scenesDisabledByFlag && state.status === "ok" && <EnableScenes hub={hub} />}
        <Button icon={<AppIcon name="images" size={15} />} disabled={!available} aria-haspopup="dialog" onClick={onOpenPicker}>{t("Choose scene…")}</Button>
        {globalSceneSet && <Button variant="minimal" icon={<AppIcon name="close" size={15} />} disabled={!available} onClick={() => save({ target: "global", scene: sceneNone })}>{t("Clear")}</Button>}
      </div>
    </Field>
    <Field setting="appearance.scene_match_theme" label={t("Match scene theme")} htmlFor="settings-scene-match"
      notice={<>
        <p className="settings-field-help">{t("Adopt the scene's recommended theme and color scheme while it is active. Turning this off restores your own palette.")}</p>
        {scene && preferred && global.matchSceneTheme && <p className="settings-field-help">{t("The scene prefers {appearance}.", { appearance: preferred })}</p>}
        {scene && !global.matchSceneTheme && <p className="settings-field-help scene-settings-hint">{t("Using your own theme.")}
          <Button variant="minimal" size="small" disabled={!available} onClick={() => save({ target: "global", matchSceneTheme: true })}>{t("Match the scene's theme")}</Button></p>}
      </>}>
      <Switch id="settings-scene-match" className="settings-checkbox" checked={global.matchSceneTheme} disabled={!available} onChange={event => save({ target: "global", matchSceneTheme: event.currentTarget.checked })} />
    </Field>
    <Field setting="appearance.scene_motion" label={t("Scene animations")} notice={<p className="settings-field-help">{t("Follow the system reduced-motion preference, always play, or pause scene shaders.")}</p>}>
      <ButtonGroup role="group" aria-label={t("Scene animations")}>
        {sceneMotions.map(motion => <Button key={motion} active={global.motion === motion} aria-pressed={global.motion === motion} disabled={!available}
          icon={<AppIcon name={motion === "on" ? "play" : motion === "off" ? "pause" : "themeSystem"} size={14} />} onClick={() => setMotion(motion)}>{t(sceneMotionLabels[motion])}</Button>)}
      </ButtonGroup>
    </Field>
    <Field setting="appearance.scene_custom_opacity" label={t("Custom surface opacity")} htmlFor="settings-scene-custom-opacity"
      notice={<p className="settings-field-help">{t("Override the active scene's default timeline and prompt surface opacity.")}</p>}>
      <Switch id="settings-scene-custom-opacity" className="settings-checkbox" checked={global.customOpacity} disabled={!available}
        onChange={event => save({ target: "global", customOpacity: event.currentTarget.checked })} />
    </Field>
    {slider("appearance.scene_timeline_opacity", "Timeline surface opacity", minimumTimelineOpacity, effective.timelineOpacity, global.timelineOpacity, floor.timeline, value => save({ target: "global", timelineOpacity: value }))}
    {slider("appearance.scene_prompt_opacity", "Prompt surface opacity", minimumPromptOpacity, effective.promptOpacity, global.promptOpacity, floor.prompt, value => save({ target: "global", promptOpacity: value }))}
  </>;
}

/** Where the scene of the pane in front comes from, when it is not the global one. */
export function sourceLabel(source: EffectiveAppearance["sceneSource"]): MessageKey {
  switch (source) {
    case "picker": return "Previewed from the picker";
    case "session": return "Previewed for this session";
    case "project-user": return "Set for this project";
    case "project-inherited": return "Inherited from the repository above";
    case "project-repo": return "Set by the repository";
    case "space": return "Set for this space";
    default: return "Global";
  }
}
