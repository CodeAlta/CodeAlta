// The hooks of the scenes: what a pane shows, resolved from the hub, and the media queries the resolution follows.
import { useEffect, useMemo, useState, useSyncExternalStore } from "react";
import type { ShownAppearance } from "../colorSchemes";
import { resolveEffectiveAppearance, selectedSceneValue, type SceneBaseline } from "./sceneResolution";
import { sceneNone, type EffectiveAppearance, type SceneLayers } from "./sceneTypes";
import { sceneContextKey, type SceneContext, type ScenesHub } from "./scenesHub";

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
 * What a pane of a context shows. The pane is watched while mounted (its layers are read, and read again when the
 * host says they changed); its catalog is read once a layer names a scene. `withPreview` makes the picker's preview
 * apply: the pane in front has it, the others show their saved appearance.
 */
export function useEffectiveAppearance(hub: ScenesHub, context: SceneContext, baseline: SceneBaseline, systemDark: boolean, reducedMotion: boolean, withPreview: boolean): EffectiveAppearance {
  const state = useSyncExternalStore(hub.subscribe, hub.getSnapshot, hub.getSnapshot);
  const preview = useSyncExternalStore(hub.preview.subscribe, withPreview ? hub.preview.get : noPreview, noPreview);
  const key = sceneContextKey(context);
  const { spaceId, projectId, sessionId } = context;
  useEffect(() => hub.watchContext({ spaceId, projectId, sessionId }), [hub, spaceId, projectId, sessionId]);
  const contextState = hub.layersOf(context);
  const layers: SceneLayers = preview ? { ...contextState.layers, pickerPreview: preview } : contextState.layers;
  const selected = selectedSceneValue(layers).value;
  const wantsCatalog = selected !== sceneNone && !state.scenesDisabled && state.epoch !== null;
  useEffect(() => { if (wantsCatalog) void hub.ensureCatalog(spaceId, projectId); }, [hub, wantsCatalog, spaceId, projectId, state.epoch]);
  const lookup = hub.lookup(spaceId, projectId);
  return useMemo(() => resolveEffectiveAppearance({ layers, baseline, systemDark, reducedMotion, scenesDisabled: state.scenesDisabled || state.epoch === null, lookup }),
    // The layers and the catalog change with the revision of the hub; the key says which context they are of.
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [state.revision, state.scenesDisabled, state.epoch, key, preview, baseline.theme, baseline.darker, baseline.colorScheme, systemDark, reducedMotion]);
}
