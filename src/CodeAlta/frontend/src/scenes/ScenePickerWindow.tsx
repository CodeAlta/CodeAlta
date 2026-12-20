// The picker of a scene: the scenes of the catalog in a grid, the one chosen on a live stage with the surfaces of a draft
// or of a conversation over it, and where the choice applies (this session, Global, the space, the project). While the
// picker is open, "Preview in window" shows the choice in the window behind; nothing is written until Apply.
import { useEffect, useMemo, useRef, useState, type CSSProperties } from "react";
import { Button, ButtonGroup, HTMLSelect, InputGroup, Menu, MenuItem, PopoverNext, Switch } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { AppWindow } from "../AppWindow";
import { showToast } from "../appToaster";
import { colorSchemeOf, customSchemeIdOf, schemePalette, schemeSwatch, type CustomColorScheme } from "../colorSchemes";
import type { MessageKey } from "../localization";
import { MeasuredSlider } from "../MeasuredSlider";
import { settingsFailure } from "../settingsEditing";
import { useShellLanguage } from "../shellLanguage";
import { SceneBackdrop } from "./SceneBackdrop";
import { resolveEffectiveAppearance, sceneSurfaceVariables, shownAppearanceOf, type SceneBaseline } from "./sceneResolution";
import { useScenesState } from "./useScenes";
import { EnableScenes, SceneBadges, SceneThumbnail, sceneMotionLabels, sceneScopeLabels } from "./SceneSettingsCard";
import { emptyScopedAppearance, maximumOpacity, minimumPromptOpacity, minimumTimelineOpacity, sceneMotions, sceneNone, type Scene, type SceneCategory,
  type SceneLayers, type SceneMotion, type SceneScopeName, type ScopedAppearance } from "./sceneTypes";
import type { SceneContext, ScenesHub } from "./scenesHub";

/** Where the choice of the picker applies. */
export type ScenePickerTarget = "session" | "global" | "space" | "project-user" | "project-repo";
/** A choice of the grid: a scene reference, `none`, or `inherit` (the scope above) for a space or a project. */
type Choice = string;
const inheritChoice = "inherit";

const categories: readonly SceneCategory[] = ["scenic", "illustrated", "shader", "minimal", "custom"];
export const sceneCategoryLabels: Readonly<Record<SceneCategory, MessageKey>> = { scenic: "Scenic", illustrated: "Illustrated", shader: "Shaders", minimal: "Minimal", custom: "Custom" };
const scopeOrder: Readonly<Record<SceneScopeName, number>> = { project: 0, space: 1, global: 2, skill: 3, builtin: 4 };

export type ScenePickerProps = Readonly<{
  hub: ScenesHub;
  /** The pane in front: its layers are the ones the picker starts from, and the ones its preview shows. */
  context: SceneContext;
  baseline: SceneBaseline; systemDark: boolean; reducedMotion: boolean;
  initialTarget: ScenePickerTarget;
  customSchemes?: readonly CustomColorScheme[] | null;
  /** What the targets are called: the space and the project of the pane in front; null where there is none. */
  spaceName: string | null; projectName: string | null;
  /** Whether a session is in front, for the session target. */
  hasSession: boolean;
  canEditSpace: boolean; canEditProject: boolean;
  onClose: () => void;
  /** Opens a draft with a prompt that creates a scene with the agent; absent where no session can start. */
  onCreateWithCodeAlta?: (prompt: string) => void;
}>;

// Preview the target and what it inherits, not an override belonging to a more specific scope.
function targetLayers(layers: SceneLayers, target: ScenePickerTarget): SceneLayers {
  if (target === "session") return layers;
  const scoped = { ...layers, sessionPreview: null };
  if (target === "project-user") return scoped;
  const repo = { ...scoped, projectUser: null, projectInherited: null, projectRepoApproved: true };
  if (target === "project-repo") return repo;
  return { ...repo, projectRepo: null, space: target === "space" ? layers.space : null };
}

// What the target has chosen now: the value the grid starts selected on.
function savedChoice(layers: SceneLayers, target: ScenePickerTarget): Choice {
  switch (target) {
    case "global": return layers.global.scene || sceneNone;
    case "session": return layers.sessionPreview ?? inheritChoice;
    case "space": return layers.space?.scene ?? inheritChoice;
    case "project-user": return layers.projectUser?.scene ?? inheritChoice;
    case "project-repo": return layers.projectRepo?.scene ?? inheritChoice;
  }
}

export function ScenePickerWindow({ hub, context, baseline, systemDark, reducedMotion, initialTarget, customSchemes, spaceName, projectName, hasSession, canEditSpace, canEditProject, onClose, onCreateWithCodeAlta }: ScenePickerProps) {
  const { t } = useShellLanguage();
  const hubState = useScenesState(hub);
  const { spaceId, projectId } = context;
  const layers = hub.layersOf(context).layers;
  const catalog = hub.catalogOf(spaceId, projectId);
  useEffect(() => hub.watchContext({ spaceId, projectId, sessionId: context.sessionId }), [hub, spaceId, projectId, context.sessionId]);
  useEffect(() => hub.watchCatalog(spaceId, projectId), [hub, spaceId, projectId]);
  const targets = useMemo(() => [
    ...(hasSession ? [{ value: "session" as const, label: t("This session") }] : []),
    { value: "global" as const, label: t("Global") },
    ...(spaceId && canEditSpace ? [{ value: "space" as const, label: t("Space: {name}", { name: spaceName ?? spaceId }) }] : []),
    ...(projectId && canEditProject ? [{ value: "project-user" as const, label: t("Project: {name}", { name: projectName ?? projectId }) }] : []),
    ...(projectId && canEditProject && initialTarget === "project-repo" ? [{ value: "project-repo" as const, label: t("Repository") }] : []),
  ], [initialTarget, hasSession, spaceId, canEditSpace, spaceName, projectId, canEditProject, projectName, t]);
  const [target, setTarget] = useState<ScenePickerTarget>(() => targets.some(item => item.value === initialTarget) ? initialTarget : "global");
  const [picked, setChoice] = useState<Choice | null>(null);
  const choice = picked ?? savedChoice(layers, target);
  const [query, setQuery] = useState("");
  const [category, setCategory] = useState<SceneCategory | "all">("all");
  const [source, setSource] = useState<SceneScopeName | "all">("all");
  const [animatedOnly, setAnimatedOnly] = useState(false);
  const [stage, setStage] = useState<"draft" | "conversation">("conversation");
  const [previewInWindow, setPreviewInWindow] = useState(false);
  const [tryMatch, setTryMatch] = useState<boolean | null>(null);
  const [tryMotion, setTryMotion] = useState<SceneMotion | null>(null);
  const [tryTimeline, setTryTimeline] = useState<number | null>(null);
  const [tryPrompt, setTryPrompt] = useState<number | null>(null);
  const [shaderSource, setShaderSource] = useState<Readonly<{ ref: string; stamp: string; source: string | null; sha256: string | null; status: string }> | null>(null);
  const [busy, setBusy] = useState(false);
  const [confirmDelete, setConfirmDelete] = useState<string | null>(null);

  const retarget = (next: ScenePickerTarget) => { setTarget(next); setChoice(null); setTryMatch(null); setTryMotion(null); setTryTimeline(null); setTryPrompt(null); };
  const choiceValue = choice === inheritChoice ? null : choice;
  const existing = (target === "space" ? layers.space : target === "project-user" ? layers.projectUser : layers.projectRepo) ?? emptyScopedAppearance;
  const scoped: ScopedAppearance = { ...existing, scene: choiceValue, matchSceneTheme: tryMatch ?? existing.matchSceneTheme, timelineOpacity: tryTimeline ?? existing.timelineOpacity,
    promptOpacity: tryPrompt ?? existing.promptOpacity };
  const stageEffective = useMemo(() => {
    const base = targetLayers(layers, target);
    const changed = target === "session" ? { ...base, sessionPreview: choiceValue }
      : target === "global" ? { ...base, global: { ...base.global, scene: choiceValue ?? sceneNone, motion: tryMotion ?? base.global.motion, matchSceneTheme: tryMatch ?? base.global.matchSceneTheme,
        customOpacity: tryTimeline !== null || tryPrompt !== null || base.global.customOpacity, timelineOpacity: tryTimeline ?? base.global.timelineOpacity, promptOpacity: tryPrompt ?? base.global.promptOpacity } }
      : { ...base, [target === "space" ? "space" : target === "project-user" ? "projectUser" : "projectRepo"]: scoped };
    return resolveEffectiveAppearance({ layers: changed, baseline, systemDark, reducedMotion, scenesDisabled: hubState.scenesDisabled, lookup: hub.lookup(spaceId, projectId) });
  }, [hub, target, layers, catalog, choiceValue, tryMotion, tryMatch, tryTimeline, tryPrompt, baseline, systemDark, reducedMotion, hubState.scenesDisabled, spaceId, projectId]);
  const selectedScene = choiceValue && choiceValue !== sceneNone ? hub.lookup(spaceId, projectId)(choiceValue) : null;
  const generation = useRef(0);
  useEffect(() => { setShaderSource(null); return () => { generation.current++; }; }, [selectedScene?.ref, selectedScene?.contentStamp]);
  const reviewed = selectedScene && shaderSource?.ref === selectedScene.ref && shaderSource.stamp === selectedScene.contentStamp ? shaderSource : null;
  const approvedDigest = reviewed?.status === "ok" && reviewed.source !== null ? reviewed.sha256 : null;

  // The window behind shows the choice while asked to; it goes back to what is saved when the picker closes.
  useEffect(() => { hub.preview.set(previewInWindow ? stageEffective : null); }, [hub, previewInWindow, stageEffective]);
  useEffect(() => () => hub.preview.set(null), [hub]);

  const scenes = useMemo(() => {
    const wanted = query.trim().toLowerCase();
    return catalog.scenes.filter(scene => (category === "all" || scene.category === category) && (source === "all" || scene.scope === source) && (!animatedOnly || scene.animated)
      && (!wanted || scene.name.toLowerCase().includes(wanted) || scene.id.includes(wanted) || scene.tags.some(tag => tag.includes(wanted)) || (scene.description?.toLowerCase().includes(wanted) ?? false)))
      .sort((left, right) => scopeOrder[left.scope] - scopeOrder[right.scope] || left.name.localeCompare(right.name));
  }, [catalog, query, category, source, animatedOnly]);
  const sources = useMemo(() => (["builtin", "global", "space", "project", "skill"] as const).filter(scope => catalog.scenes.some(scene => scene.scope === scope)), [catalog]);

  const fail = (status: string, message: string | null) => {
    const failure = settingsFailure(status, message);
    if (failure) showToast({ message: `${t(failure.key)}${failure.detail ? ` ${failure.detail}` : ""}`, intent: failure.intent, icon: "warning-sign", timeout: 6000 });
    return !failure;
  };
  async function apply() {
    setBusy(true);
    const customOpacity = tryTimeline !== null || tryPrompt !== null;
    const reply = target === "global"
      ? await hub.setSelection(context, { target: "global", scene: choice, matchSceneTheme: tryMatch, motion: tryMotion,
        ...(customOpacity ? { customOpacity: true, timelineOpacity: tryTimeline ?? layers.global.timelineOpacity, promptOpacity: tryPrompt ?? layers.global.promptOpacity } : {}) })
      : target === "session" ? await hub.setSelection(context, { target: "session", scene: choiceValue })
      : await hub.setSelection(context, { target, appearance: scoped });
    setBusy(false);
    if (fail(reply.status, reply.message)) { hub.preview.set(null); onClose(); }
  }
  async function act(action: "duplicate" | "reveal" | "delete", scene: Scene) {
    setBusy(true);
    let made: string | null = null;
    let reply: Readonly<{ status: string; message: string | null }>;
    if (action === "duplicate") {
      const duplicated = await hub.duplicate({ sourceRef: scene.ref, targetScope: "global", targetId: null, newName: null, spaceId, projectId });
      made = duplicated.sceneRef; reply = duplicated;
    } else reply = action === "reveal" ? await hub.reveal({ sceneRef: scene.ref, spaceId, projectId }) : await hub.delete({ sceneRef: scene.ref, spaceId, projectId });
    setBusy(false);
    setConfirmDelete(null);
    if (!fail(reply.status, reply.message)) return;
    // A deleted scene leaves the choice; a copy becomes the choice.
    if (action === "delete" && choice === scene.ref) { const saved = savedChoice(layers, target); setChoice(saved === scene.ref ? sceneNone : saved); }
    if (made) setChoice(made);
  }
  async function readShader(scene: Scene) {
    const attempt = ++generation.current;
    setShaderSource({ ref: scene.ref, stamp: scene.contentStamp, source: null, sha256: null, status: "loading" });
    const reply = await hub.shaderSource({ sceneRef: scene.ref, spaceId, projectId });
    if (attempt === generation.current) setShaderSource({ ref: scene.ref, stamp: scene.contentStamp, source: reply.source, sha256: reply.sha256, status: reply.status });
  }
  async function approveShader(scene: Scene) {
    const sha = approvedDigest;
    if (!sha) return;
    setBusy(true);
    const reply = await hub.approve({ kind: "custom-shader", sceneRef: scene.ref, expectedSha256: sha, projectId, spaceId });
    setBusy(false);
    if (fail(reply.status, reply.message)) showToast({ message: t("Shader approved: {name} animates now.", { name: scene.name }), intent: "success", icon: "tick", timeout: 4000 });
  }

  const schemeDot = (scene: Scene) => {
    const id = scene.appearance.preferredColorScheme;
    if (!id || customSchemeIdOf(id) !== null) return null;
    const sceneVariant = scene.appearance.preferredTheme === "light" ? "light" : scene.appearance.preferredDarker ? "darker" : "dark";
    const sw = schemeSwatch(schemePalette(colorSchemeOf(id), sceneVariant), sceneVariant);
    const dotColor = id === "blueprint" ? sw.accent : sw.tint;
    return <span className="scene-card-scheme" title={id} style={{ background: `linear-gradient(135deg, ${sw.background} 0 42%, ${dotColor} 42% 100%)` }} />;
  };
  const { palette, theme } = shownAppearanceOf(stageEffective, customSchemes ?? null);
  const swatch = schemeSwatch(palette, theme);
  const stageStyle = { ...sceneSurfaceVariables(stageEffective), colorScheme: theme, color: swatch.foreground,
    "--bg": swatch.background, "--panel": theme === "light" ? palette.white : palette["dark-gray-2"],
    "--panel-2": theme === "light" ? palette["light-gray-5"] : palette["dark-gray-3"], "--text": swatch.foreground,
    "--muted": theme === "light" ? palette["gray-1"] : palette["gray-4"], "--accent": swatch.accent,
    "--user-accent": theme === "light" ? palette["violet-3"] : palette["violet-4"] } as CSSProperties;
  const inheritable = target !== "global";
  const createPrompt = t("Use the codealta-scenes skill to create a session scene. Ask me about mood and colors, start from a similar built-in scene, and give it a name, preview and backdrop. Apply it when ready. Target: {target}.", { target: targets.find(item => item.value === target)?.label ?? t("Global") });
  return <AppWindow storageKey="codealta.desktop.window.scenePicker.v1" className="scene-picker-dialog" titleId="scene-picker-title" title={t("Choose a scene")}
    preferredSize={viewport => ({ width: Math.min(1180, viewport.width - 40), height: Math.min(820, viewport.height - 40) })} minimumSize={{ width: 520, height: 420 }}
    onClose={onClose} closeLabel={t("Close")} keepOnOutsidePress onCancel={event => { event.preventDefault(); onClose(); }}
    onKeyDown={event => { event.stopPropagation(); if (event.key === "Escape" && !event.nativeEvent.isComposing && !confirmDelete) { event.preventDefault(); onClose(); } }}>
    <div className="scene-picker">
      <div className="scene-picker-top">
        <label className="scene-picker-target">{t("Apply to")}
          <HTMLSelect value={target} onChange={event => retarget(event.currentTarget.value as ScenePickerTarget)} aria-label={t("Apply to")}>
            {targets.map(item => <option key={item.value} value={item.value}>{item.label}</option>)}
          </HTMLSelect>
        </label>
        <div className="scene-picker-filters">
          <InputGroup type="search" leftIcon="search" placeholder={t("Search scenes")} value={query} onValueChange={setQuery} aria-label={t("Search scenes")} />
          <span className="scene-picker-chips" role="group" aria-label={t("Category")}>
            <button type="button" className="scene-chip" aria-pressed={category === "all"} onClick={() => setCategory("all")}>{t("All")}</button>
            {categories.map(item => <button type="button" key={item} className="scene-chip" aria-pressed={category === item} onClick={() => setCategory(item)}>{t(sceneCategoryLabels[item])}</button>)}
          </span>
          {sources.length > 1 && <HTMLSelect value={source} onChange={event => setSource(event.currentTarget.value as SceneScopeName | "all")} aria-label={t("Source")}>
            <option value="all">{t("All sources")}</option>
            {sources.map(scope => <option key={scope} value={scope}>{t(sceneScopeLabels[scope])}</option>)}
          </HTMLSelect>}
          <Switch className="settings-checkbox" checked={animatedOnly} label={t("Animated only")} onChange={event => setAnimatedOnly(event.currentTarget.checked)} />
        </div>
      </div>
      <div className="scene-picker-grid" role="listbox" aria-label={t("Scenes")}>
        <button type="button" className="scene-card scene-card-none" role="option" aria-selected={choice === sceneNone} aria-pressed={choice === sceneNone} onClick={() => setChoice(sceneNone)}>
          <SceneThumbnail scene={null} /><span className="scene-card-title"><span>{t("None")}</span></span>
          <span className="scene-card-meta"><span className="settings-field-help">{t(inheritable ? "No scene, whatever the scope above shows." : "No scene behind the sessions.")}</span></span>
        </button>
        {inheritable && <button type="button" className="scene-card scene-card-inherit" role="option" aria-selected={choice === inheritChoice} aria-pressed={choice === inheritChoice} onClick={() => setChoice(inheritChoice)}>
          <span className="scene-thumbnail"><AppIcon name="inherit" size={18} /></span><span className="scene-card-title"><span>{t("Inherit")}</span></span>
          <span className="scene-card-meta"><span className="settings-field-help">{t(target === "session" ? "Restore the inherited scene for this session." : target === "space" ? "The global scene." : "Inherit")}</span></span>
        </button>}
        {scenes.map(scene => <div key={scene.ref} className="scene-card" role="option" aria-selected={choice === scene.ref} aria-pressed={choice === scene.ref} tabIndex={0}
          onClick={() => setChoice(scene.ref)} onKeyDown={event => { if (event.key === "Enter" || event.key === " ") { event.preventDefault(); setChoice(scene.ref); } }}>
          <SceneThumbnail scene={scene} />
          <span className="scene-card-title"><span>{scene.name}</span>{schemeDot(scene)}{choice === scene.ref && <AppIcon name="check" size={14} />}</span>
          <span className="scene-card-meta"><SceneBadges scene={scene} /></span>
          <PopoverNext placement="bottom-end" content={<Menu>
            <MenuItem icon={<AppIcon name="duplicate" size={14} />} text={t("Duplicate to Global")} disabled={busy} onClick={() => void act("duplicate", scene)} />
            <MenuItem icon={<AppIcon name="folder" size={14} />} text={t("Open folder")} disabled={busy} onClick={() => void act("reveal", scene)} />
            {scene.editable && <MenuItem icon={<AppIcon name="trash" size={14} />} text={t("Delete scene…")} intent="danger" disabled={busy} onClick={() => setConfirmDelete(scene.ref)} />}
          </Menu>}>
            <Button className="scene-card-menu" variant="minimal" size="small" icon={<AppIcon name="ellipsis" size={14} />} aria-label={t("Scene actions for {name}", { name: scene.name })} onClick={event => event.stopPropagation()} />
          </PopoverNext>
          {confirmDelete === scene.ref && <PopoverNext isOpen placement="bottom" onInteraction={open => { if (!open) setConfirmDelete(null); }} content={<div className="provider-settings-confirm" onClick={event => event.stopPropagation()}>
            <p>{t("Delete {name}? Its folder and its files are removed.", { name: scene.name })}</p>
            <Button intent="danger" disabled={busy} onClick={() => void act("delete", scene)}>{t("Delete")}</Button></div>}><span aria-hidden="true" /></PopoverNext>}
        </div>)}
        {catalog.loaded && scenes.length === 0 && <p className="scene-picker-empty">{t("No scene matches.")}</p>}
        {!catalog.loaded && <p className="scene-picker-empty">{t("Loading…")}</p>}
      </div>
      <div className="scene-picker-side">
        <div className="scene-stage-tabs">
          <ButtonGroup role="group" aria-label={t("Preview")}>
            <Button size="small" active={stage === "draft"} aria-pressed={stage === "draft"} onClick={() => setStage("draft")}>{t("New session")}</Button>
            <Button size="small" active={stage === "conversation"} aria-pressed={stage === "conversation"} onClick={() => setStage("conversation")}>{t("Conversation")}</Button>
          </ButtonGroup>
          <Switch className="settings-checkbox" checked={previewInWindow} label={t("Preview in window")} onChange={event => setPreviewInWindow(event.currentTarget.checked)} />
        </div>
        <div className="scene-stage" data-theme-of-stage={stageEffective.theme} style={stageStyle}>
          {stageEffective.scene
            ? <SceneBackdrop scene={stageEffective.scene} visible observing paused={stageEffective.animationsPaused} priority="picker" theme={stageEffective.theme} paletteKey={`${stageEffective.theme}|${stageEffective.colorScheme}`} />
            : (stage === "draft" || stageEffective.unresolvedRef) && <div className="scene-stage-empty">{t(stageEffective.unresolvedRef ? "This scene cannot be shown yet." : "No scene")}</div>}
          <div className="scene-stage-content">
            {stage === "draft"
              ? <div className="scene-stage-welcome"><div className="scene-stage-pill"><strong>CodeAlta</strong>{t("Next session will start in {project} from folder {folder}.", { project: projectName ?? t("Project"), folder: "~" })}</div></div>
              : <div className="scene-stage-cards">
                <div className="scene-stage-card" data-kind="user"><strong>{t("You")}</strong>{t("Explain how this code works.")}</div>
                <div className="scene-stage-card" data-kind="tool"><strong>read_file</strong>src/example.ts</div>
                <div className="scene-stage-card" data-kind="assistant"><strong>{t("Assistant")}</strong>{t("The requested change is complete.")}<pre>{"export const example = true;"}</pre></div>
              </div>}
            <div className="scene-stage-prompt"><div className="scene-stage-prompt-editor" /><div className="scene-stage-prompt-bar"><span /><span /></div></div>
          </div>
        </div>
        <section className="scene-side-section">
          <h3>{selectedScene?.name ?? (choice === inheritChoice ? t("Inherit") : t("None"))}</h3>
          {selectedScene?.description && <p className="scene-side-description">{selectedScene.description}</p>}
          {selectedScene && <SceneBadges scene={selectedScene} effective={stageEffective} />}
          {selectedScene?.author && <p className="settings-field-help">{t("By {author}", { author: selectedScene.author })}</p>}
        </section>
        {selectedScene?.shader?.preset === "custom" && selectedScene.scope !== "builtin" && <section className="scene-side-section">
          <h3>{t("Custom shader")}</h3>
          <code className="scene-shader-digest">SHA-256 {reviewed && reviewed.sha256 ? reviewed.sha256 : "—"}</code>
          <div className="scene-side-row">
            <Button size="small" icon={<AppIcon name="code" size={14} />} disabled={reviewed?.status === "loading"} onClick={() => void readShader(selectedScene)}>{t("Show source")}</Button>
            {!selectedScene.trusted
              ? <Button size="small" intent="primary" icon={<AppIcon name="shieldCheck" size={14} />} disabled={busy || !approvedDigest} onClick={() => void approveShader(selectedScene)}>{t("Approve & enable shader")}</Button>
              : <span className="scene-badge" data-kind="accent"><AppIcon name="shieldCheck" size={11} />{t("Approved")}</span>}
          </div>
          {reviewed && reviewed.source !== null && <pre className="scene-shader-source">{reviewed.source}</pre>}
          {reviewed && reviewed.status !== "ok" && reviewed.status !== "loading" && <p className="settings-field-help">{t("The shader source could not be read.")}</p>}
        </section>}
        {target !== "session" && <section className="scene-side-section">
          <div className="scene-side-row"><label htmlFor="scene-picker-match">{t("Match scene theme")}</label>
            <Switch id="scene-picker-match" className="settings-checkbox" checked={stageEffective.matchSceneTheme} onChange={event => setTryMatch(event.currentTarget.checked)} /></div>
          {target === "global" && <div className="scene-side-row"><label>{t("Scene animations")}</label>
            <ButtonGroup role="group" aria-label={t("Scene animations")}>
              {sceneMotions.map(motion => <Button key={motion} size="small" active={stageEffective.motion === motion} aria-pressed={stageEffective.motion === motion} onClick={() => setTryMotion(motion)}>{t(sceneMotionLabels[motion])}</Button>)}
            </ButtonGroup></div>}
          <OpacityRow label={t("Timeline surface opacity")} minimum={minimumTimelineOpacity} value={stageEffective.timelineOpacity} touched={tryTimeline !== null} onChange={setTryTimeline} />
          <OpacityRow label={t("Prompt surface opacity")} minimum={minimumPromptOpacity} value={stageEffective.promptOpacity} touched={tryPrompt !== null} onChange={setTryPrompt} />
          <p className="settings-field-help">{t(target === "global" ? "The sliders you move become your custom opacity." : "The sliders you move are saved for this scope.")}</p>
        </section>}
      </div>
      <footer className="scene-picker-footer">
        <span>
          <Button variant="minimal" icon={<AppIcon name="folder" size={15} />} disabled={busy} onClick={() => void hub.reveal({ sceneRef: null, spaceId, projectId })}>{t("Open scenes folder")}</Button>
          {onCreateWithCodeAlta && <Button variant="minimal" icon={<AppIcon name="prompt" size={15} />} onClick={() => { hub.preview.set(null); onCreateWithCodeAlta(createPrompt); }}>{t("Create with CodeAlta…")}</Button>}
        </span>
        <span>
          {hubState.scenesDisabled && !hubState.scenesDisabledByFlag && hub.layersOf(context).status === "ok" && <EnableScenes hub={hub} />}
          <Button onClick={onClose}>{t("Cancel")}</Button>
          <Button intent="primary" disabled={busy || hubState.scenesDisabled || !targets.some(item => item.value === target) || hub.layersOf(context).status !== "ok" || !!stageEffective.unresolvedRef && stageEffective.unresolvedRef.reason !== "approval_required"} onClick={() => void apply()}>{t("Apply")}</Button>
        </span>
      </footer>
    </div>
  </AppWindow>;
}

function OpacityRow({ label, minimum, value, touched, onChange }: { label: string; minimum: number; value: number; touched: boolean; onChange: (value: number | null) => void }) {
  const { t } = useShellLanguage();
  return <div className="scene-side-row">
    <label>{label}</label>
    <div className="scene-opacity-field">
      <MeasuredSlider className="scene-opacity-slider" min={minimum} max={maximumOpacity} stepSize={1} labelStepSize={maximumOpacity - minimum} labelRenderer={false} value={value}
        onChange={next => { if (next !== value) onChange(next); }} handleHtmlProps={{ "aria-label": label }} />
      <output>{value}%</output>
      <Button variant="minimal" size="small" disabled={!touched} onClick={() => onChange(null)}>{t("Reset")}</Button>
    </div>
  </div>;
}
