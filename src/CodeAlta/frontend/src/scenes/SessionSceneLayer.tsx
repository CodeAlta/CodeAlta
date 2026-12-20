// The layer around a draft or a running session: its scene behind, the pane over it with translucent surfaces. Without
// a scene it is nothing: the pane renders as it always did, with no element, no style and no listener added.
import { useEffect, useRef, type CSSProperties, type ReactNode } from "react";
import { showToast } from "../appToaster";
import { useShellLanguage } from "../shellLanguage";
import { SceneBackdrop } from "./SceneBackdrop";
import { sceneSurfaceVariables, type SceneBaseline } from "./sceneResolution";
import type { EffectiveAppearance, Scene } from "./sceneTypes";
import type { SceneContext, ScenesHub } from "./scenesHub";
import { useEffectiveAppearance } from "./useScenes";
import type { SceneSlotPriority } from "./webglContextPool";

/**
 * The layer of one pane of the window: resolves what the pane's context shows and puts the layer around the pane.
 * A pane whose context shows no scene renders its children alone.
 */
export function SessionPaneScene({ hub, context, baseline, systemDark, reducedMotion, withPreview, visible, observing, focused, paletteKey, children }: {
  hub: ScenesHub; context: SceneContext; baseline: SceneBaseline; systemDark: boolean; reducedMotion: boolean;
  /** The pane in front shows the picker's preview; the others their saved appearance. */
  withPreview: boolean;
  visible: boolean; observing: boolean; focused: boolean; paletteKey: string; children: ReactNode;
}) {
  const effective = useEffectiveAppearance(hub, context, baseline, systemDark, reducedMotion, withPreview);
  // When the pane was last in front: the pool serves the most recently focused visible panes first.
  const focusedAt = useRef(0);
  useEffect(() => { if (focused) focusedAt.current = Date.now(); }, [focused]);
  return <SessionSceneLayer effective={effective} visible={visible} observing={observing} focused={focused} focusedAt={focused ? Date.now() : focusedAt.current} paletteKey={paletteKey}>{children}</SessionSceneLayer>;
}

export function SessionSceneLayer({ effective, visible, observing, focused = false, focusedAt = 0, paletteKey, priority, children }: {
  effective: EffectiveAppearance;
  /** Whether the pane is on screen. */
  visible: boolean;
  /** Whether the pane is looked at: in the workspace view, not behind Settings. */
  observing: boolean;
  /** Whether the pane is the active one of the window. */
  focused?: boolean;
  /** When the pane was last focused, for the order the pool serves the visible panes in. */
  focusedAt?: number;
  /** Changes when the palette of the window does. */
  paletteKey: string;
  /** The slot the backdrop asks for; the focused pane's by default. */
  priority?: SceneSlotPriority;
  children: ReactNode;
}) {
  if (!effective.scene) return <>{children}</>;
  return <SceneHost scene={effective.scene} effective={effective} visible={visible} observing={observing} focused={focused} focusedAt={focusedAt} paletteKey={paletteKey} priority={priority}>{children}</SceneHost>;
}

function SceneHost({ scene, effective, visible, observing, focused, focusedAt, paletteKey, priority, children }: {
  scene: Scene; effective: EffectiveAppearance; visible: boolean; observing: boolean; focused: boolean; focusedAt: number;
  paletteKey: string; priority?: SceneSlotPriority; children: ReactNode;
}) {
  const { t } = useShellLanguage();
  const said = useRef(false);
  const style = sceneSurfaceVariables(effective) as CSSProperties;
  return <div className="session-scene-host" data-has-scene="true" data-scene-tone={scene.appearance.tone} data-scene-theme={effective.theme} style={style}>
    <SceneBackdrop scene={scene} visible={visible} observing={observing} paused={effective.animationsPaused} priority={priority ?? (focused ? "focused" : "visible")}
      focusedAt={focusedAt} theme={effective.theme} paletteKey={paletteKey}
      onDegraded={() => {
        if (said.current) return;
        said.current = true;
        showToast({ message: t("Scene animation paused to keep CodeAlta responsive."), intent: "none", icon: "pause", timeout: 6000 }, "scene-degraded");
      }} />
    <div className="session-scene-foreground">{children}</div>
  </div>;
}
