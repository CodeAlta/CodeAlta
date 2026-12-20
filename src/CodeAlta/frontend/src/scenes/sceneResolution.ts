// The cascade of scoped appearance, property by property (plan §6.2). Pure and deterministic: the window gives the layers
// of a pane, the global theme of the window and the catalog, and gets what the pane shows.
import { colorSchemeOf, customSchemeIdOf, defaultColorScheme, schemePalette, type CustomColorScheme, type ShownAppearance } from "../colorSchemes";
import { colorVariant, effectiveTheme, type Theme } from "../windowPreferences";
import { emptySceneLayers, defaultDarkPromptOpacity, defaultDarkTimelineOpacity, defaultLightPromptOpacity, defaultLightTimelineOpacity, defaultPromptBlur, isSceneRef, maximumOpacity,
  minimumPromptOpacity, minimumTimelineOpacity, readabilityFloorDark, readabilityFloorLight, sceneNone, type EffectiveAppearance, type Scene, type SceneLayers,
  type SceneMotion, type SceneSource, type ScopedAppearance } from "./sceneTypes";

/** The theme of the window before any scene: what Settings › Appearance and the title bar keep. */
export type SceneBaseline = Readonly<{ theme: Theme; darker: boolean; colorScheme: string }>;

export type ResolveSceneInput = Readonly<{
  layers: SceneLayers;
  baseline: SceneBaseline;
  /** Whether the operating system prefers a dark theme: what `system` resolves to. */
  systemDark: boolean;
  /** Whether the operating system asks for reduced motion: `auto` pauses then. */
  reducedMotion: boolean;
  /** The window started with `--no-scenes`, or the user disabled every scene: nothing is shown, whatever is configured. */
  scenesDisabled: boolean;
  /** The scene a reference names in the catalog of the pane; null when the catalog has none. */
  lookup: (ref: string) => Scene | null;
}>;

// The rank of each scope: a higher one wins. The recommendation of a scene has the rank of the scope that chose the
// scene; the global theme of the window (`baseline`) is below everything.
const ranks: Readonly<Record<SceneSource, number>> = { picker: 7, session: 6, "project-user": 5, "project-inherited": 4, "project-repo": 3, space: 2, global: 1, scene: 1, baseline: 0, none: 0 };

type Explicit<T> = Readonly<{ value: T; source: SceneSource }>;

// The scoped layers that can set a property, highest first; the repository's only once approved.
function scopedLayers(layers: SceneLayers): readonly Readonly<{ source: SceneSource; value: ScopedAppearance }>[] {
  const list: Readonly<{ source: SceneSource; value: ScopedAppearance }>[] = [];
  if (layers.projectUser) list.push({ source: "project-user", value: layers.projectUser });
  if (layers.projectInherited) list.push({ source: "project-inherited", value: layers.projectInherited });
  if (layers.projectRepo && layers.projectRepoApproved) list.push({ source: "project-repo", value: layers.projectRepo });
  if (layers.space) list.push({ source: "space", value: layers.space });
  return list;
}

function explicitOf<K extends keyof ScopedAppearance>(layers: SceneLayers, property: K): Explicit<NonNullable<ScopedAppearance[K]>> | null {
  for (const layer of scopedLayers(layers)) {
    const value = layer.value[property];
    if (value !== null) return { value: value as NonNullable<ScopedAppearance[K]>, source: layer.source };
  }
  return null;
}

/** The scene each context would show, before the catalog is consulted: the first scope that chooses one, or `none`. */
export function selectedSceneValue(layers: SceneLayers): Readonly<{ value: string; source: SceneSource }> {
  if (layers.pickerPreview?.scene) return { value: layers.pickerPreview.scene, source: "picker" };
  if (layers.sessionPreview) return { value: layers.sessionPreview, source: "session" };
  for (const layer of scopedLayers(layers)) if (layer.value.scene !== null) return { value: layer.value.scene, source: layer.source };
  return { value: layers.global.scene || sceneNone, source: "global" };
}

/** The default opacity of each theme: where no scene and no setting says otherwise. */
export function themeOpacityFloor(theme: "dark" | "light"): Readonly<{ timeline: number; prompt: number }> {
  return theme === "light" ? { timeline: defaultLightTimelineOpacity, prompt: defaultLightPromptOpacity } : { timeline: defaultDarkTimelineOpacity, prompt: defaultDarkPromptOpacity };
}

/** Whether an opacity is below what keeps text readable in a theme: the settings say so then. */
export function opacityBelowReadable(theme: "dark" | "light", opacity: number): boolean {
  return opacity < (theme === "light" ? readabilityFloorLight : readabilityFloorDark);
}

const clamp = (value: number, minimum: number) => Math.min(maximumOpacity, Math.max(minimum, Math.round(value)));

/**
 * Resolves what a pane shows. The scene comes from the highest scope that chooses one (`none` included); a missing,
 * invalid or unapproved reference shows no scene and says why. Theme, darker and color scheme resolve each on its own:
 * the scene's recommendation, when matching is on, beats the global theme and every explicit override at a scope that
 * is not strictly above the one that chose the scene. Opacities take an explicit override, else the scene's default
 * (unless the global custom opacity is on), else the global sliders or the floor of the theme.
 */
export function resolveEffectiveAppearance(input: ResolveSceneInput): EffectiveAppearance {
  const { baseline } = input;
  const layers = input.scenesDisabled ? emptySceneLayers : input.layers;
  const selected = selectedSceneValue(layers);
  let scene: Scene | null = null;
  let unresolved: EffectiveAppearance["unresolvedRef"] = null;
  let sceneSource: SceneSource = "none";
  if (!input.scenesDisabled && selected.value !== sceneNone) {
    if (!isSceneRef(selected.value)) unresolved = { ref: selected.value, reason: "invalid", source: selected.source };
    else {
      const found = input.lookup(selected.value);
      if (!found) unresolved = { ref: selected.value, reason: "missing", source: selected.source };
      else if (!found.trusted) unresolved = { ref: selected.value, reason: "approval_required", source: selected.source };
      else { scene = found; sceneSource = selected.source; }
    }
  }
  const sceneRank = scene ? ranks[sceneSource] : -1;

  const matchExplicit = layers.pickerPreview?.matchSceneTheme ?? null;
  const matchScoped = explicitOf(layers, "matchSceneTheme");
  const match = matchExplicit !== null ? { value: matchExplicit, source: "picker" as const } : matchScoped ?? { value: layers.global.matchSceneTheme, source: "global" as const };
  const recommends = <T,>(preferred: T | null, explicit: Explicit<T> | null): Explicit<T> | null =>
    scene && match.value && preferred !== null && (!explicit || ranks[explicit.source] <= sceneRank) ? { value: preferred, source: "scene" } : null;

  const themeExplicit = explicitOf(layers, "theme");
  const themeChoice = recommends<Theme>(scene?.appearance.preferredTheme ?? null, themeExplicit) ?? themeExplicit ?? { value: baseline.theme, source: "baseline" as const };
  const theme = effectiveTheme(themeChoice.value, input.systemDark);
  const darkerExplicit = explicitOf(layers, "darker");
  const darker = recommends(scene?.appearance.preferredDarker ?? null, darkerExplicit) ?? darkerExplicit ?? { value: baseline.darker, source: "baseline" as const };
  const schemeExplicit = explicitOf(layers, "colorScheme");
  const colorScheme = recommends(scene?.appearance.preferredColorScheme ?? null, schemeExplicit) ?? schemeExplicit ?? { value: baseline.colorScheme, source: "baseline" as const };

  const motion: SceneMotion = layers.pickerPreview?.motion ?? layers.global.motion;
  const floor = themeOpacityFloor(theme);
  const custom = layers.global.customOpacity;
  const opacity = (property: "timelineOpacity" | "promptOpacity", minimum: number, sceneDefault: number | null | undefined, floorValue: number): Explicit<number> => {
    const picked = layers.pickerPreview?.[property];
    if (typeof picked === "number") return { value: clamp(picked, minimum), source: "picker" };
    const explicit = explicitOf(layers, property);
    if (explicit) return { value: clamp(explicit.value, minimum), source: explicit.source };
    if (scene && !custom && typeof sceneDefault === "number") return { value: clamp(sceneDefault, minimum), source: "scene" };
    if (custom) return { value: clamp(layers.global[property], minimum), source: "global" };
    return { value: floorValue, source: "baseline" };
  };
  const timeline = opacity("timelineOpacity", minimumTimelineOpacity, scene?.surface.timelineOpacity, floor.timeline);
  const prompt = opacity("promptOpacity", minimumPromptOpacity, scene?.surface.promptOpacity, floor.prompt);

  return {
    scene, sceneRef: scene?.ref ?? null, sceneSource, unresolvedRef: unresolved,
    repoApprovalPending: !!layers.projectRepo && !layers.projectRepoApproved,
    theme, darker: theme === "light" ? false : darker.value, colorScheme: colorScheme.value,
    matchSceneTheme: match.value, motion, animationsPaused: motion === "off" || (motion === "auto" && input.reducedMotion),
    customOpacity: custom, timelineOpacity: timeline.value, promptOpacity: prompt.value, promptBlur: scene?.surface.promptBlur ?? defaultPromptBlur,
    sources: { theme: themeChoice.source, darker: darker.source, colorScheme: colorScheme.source, timelineOpacity: timeline.source, promptOpacity: prompt.source, matchSceneTheme: match.source },
  };
}

/**
 * Whether a theme, darker or color scheme the user changes by hand (Settings, the title bar) should turn the global
 * "match scene theme" off: it is on from the global preference and a scene is shown through it, so the change would
 * otherwise be invisible. A match a space or a project sets explicitly is theirs, and stays.
 */
export function releasesMatchOnManualChange(effective: EffectiveAppearance): boolean {
  return effective.scene !== null && effective.matchSceneTheme && effective.sources.matchSceneTheme === "global";
}

/** Whether what a pane shows differs from the baseline in a way the shell has to draw: its theme, darker or scheme. */
export function differsFromBaseline(effective: EffectiveAppearance, baseline: SceneBaseline, systemDark: boolean): boolean {
  return effective.theme !== effectiveTheme(baseline.theme, systemDark) || effective.darker !== (effective.theme === "light" ? false : baseline.darker)
    || effective.colorScheme !== baseline.colorScheme;
}

/**
 * The appearance the shell shows for a pane: the palette of its color scheme in its theme. A custom scheme the host
 * does not list falls back to Blueprint's, as a saved selection of a missing scheme does.
 */
export function shownAppearanceOf(effective: Pick<EffectiveAppearance, "theme" | "darker" | "colorScheme">, customSchemes: readonly CustomColorScheme[] | null): ShownAppearance {
  const variant = colorVariant(effective.theme, effective.darker);
  const customId = customSchemeIdOf(effective.colorScheme);
  const custom = customId === null ? null : customSchemes?.find(scheme => scheme.id === customId) ?? null;
  const scheme = customId === null ? colorSchemeOf(effective.colorScheme) : custom ?? colorSchemeOf(defaultColorScheme);
  const selection = customId === null ? (scheme.id === effective.colorScheme ? effective.colorScheme : defaultColorScheme) : custom ? effective.colorScheme : defaultColorScheme;
  return { theme: effective.theme, scheme: selection, palette: schemePalette(scheme, variant) };
}

/** The CSS custom properties of a pane with a scene: its surfaces and the blur of its prompt. */
export function sceneSurfaceVariables(effective: Pick<EffectiveAppearance, "timelineOpacity" | "promptOpacity" | "promptBlur">): Readonly<Record<string, string>> {
  return { "--scene-timeline-opacity": `${effective.timelineOpacity}%`, "--scene-prompt-opacity": `${effective.promptOpacity}%`, "--scene-prompt-blur": `${effective.promptBlur}px` };
}
