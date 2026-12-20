// The hooks of the scenes: what a pane shows, resolved from the hub, and the media queries the resolution follows.
import { useEffect, useMemo, useState, useSyncExternalStore } from "react";
import type { ShownAppearance } from "../colorSchemes";
import { resolveEffectiveAppearance, selectedSceneValue, type SceneBaseline } from "./sceneResolution";
import { sceneNone, type EffectiveAppearance, type SceneLayers } from "./sceneTypes";
import { sceneContextKey, type SceneContext, type ScenesHub, type ScenesHubState } from "./scenesHub";

const reducedMotionQuery = "(prefers-reduced-motion: reduce)";

/** A short text that changes when a shown appearance does: the shaders read the colors of the window again then. */
export function paletteKeyOf(appearance: ShownAppearance): string {
  let hash = 0x811c9dc5;
  const text = JSON.stringify(appearance.palette);
  for (let index = 0; index < text.length; index++) hash = Math.imul(hash ^ text.charCodeAt(index), 0x01000193);
  return `${appearance.theme}|${appearance.scheme}|${(hash >>> 0).toString(16)}`;
}

/** Whether the operating system asks for reduced motion. */
export function useReducedMotion(): boolean {
  const [reduced, setReduced] = useState(() => typeof matchMedia === "function" && matchMedia(reducedMotionQuery).matches);
  useEffect(() => {
    if (typeof matchMedia !== "function") return;
    const media = matchMedia(reducedMotionQuery);
    const change = () => setReduced(media.matches);
    change();
    media.addEventListener("change", change);
    return () => media.removeEventListener("change", change);
  }, []);
  return reduced;
}

const noPreview = () => null;

/**
 * The state of the hub for what shows the scenes to the user (Settings › Appearance, the picker, the appearance of a
 * space or of a project): the hub reads the host from then on, even one that has no scene configured yet.
 */
export function useScenesState(hub: ScenesHub): ScenesHubState {
  useEffect(() => { hub.wake(); }, [hub]);
  return useSyncExternalStore(hub.subscribe, hub.getSnapshot, hub.getSnapshot);
}

/**
 * What a pane of a context shows. The pane is watched while mounted (its layers are read, and read again when the
 * host says they changed); its catalog is read while a layer names a scene. `withPreview` makes the picker's preview
 * apply: the pane in front has it, the others show their saved appearance. A hub that only listens (no scene is
 * configured anywhere) reads nothing for the pane.
 */
export function useEffectiveAppearance(hub: ScenesHub, context: SceneContext, baseline: SceneBaseline, systemDark: boolean, reducedMotion: boolean, withPreview: boolean): EffectiveAppearance {
  const state = useSyncExternalStore(hub.subscribe, hub.getSnapshot, hub.getSnapshot);
  const preview = useSyncExternalStore(hub.preview.subscribe, withPreview ? hub.preview.get : noPreview, noPreview);
  const key = sceneContextKey(context);
  const { spaceId, projectId, sessionId } = context;
  useEffect(() => state.active ? hub.watchContext({ spaceId, projectId, sessionId }) : undefined, [hub, state.active, spaceId, projectId, sessionId]);
  const contextState = hub.layersOf(context);
  const layers: SceneLayers = contextState.layers;
  const selected = selectedSceneValue(layers).value;
  const wantsCatalog = selected !== sceneNone && !state.scenesDisabled && state.active && state.epoch !== null;
  useEffect(() => wantsCatalog ? hub.watchCatalog(spaceId, projectId) : undefined, [hub, wantsCatalog, spaceId, projectId]);
  const lookup = hub.lookup(spaceId, projectId);
  return useMemo(() => !state.scenesDisabled && state.epoch && preview ? { ...preview, sceneSource: preview.scene ? "picker" as const : preview.sceneSource } : resolveEffectiveAppearance({ layers, baseline, systemDark, reducedMotion, scenesDisabled: state.scenesDisabled || state.epoch === null, lookup }),
    // The layers and the catalog change with the revision of the hub; the key says which context they are of.
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [state.revision, state.scenesDisabled, state.epoch, key, preview, baseline.theme, baseline.darker, baseline.colorScheme, systemDark, reducedMotion]);
}
