// The scene of a draft or of a running session: its backdrop behind the pane, and translucent surfaces on the pane.
// The pane is never wrapped: it stays where React put it whether a scene is shown or not, so that a scene that comes,
// changes or goes mounts nothing of the workspace again (its editor, its scroll position and its focus stay). Without
// a scene nothing is added: no element, no attribute, no style and no listener.
import { useEffect, useLayoutEffect, useRef, type ReactNode } from "react";
import { showToast } from "../appToaster";
import { useShellLanguage } from "../shellLanguage";
import { SceneBackdrop } from "./SceneBackdrop";
import { sceneSurfaceVariables, type SceneBaseline } from "./sceneResolution";
import type { EffectiveAppearance, Scene } from "./sceneTypes";
import { sceneContextKey, type SceneContext, type ScenesHub } from "./scenesHub";
import { useEffectiveAppearance } from "./useScenes";
import type { SceneSlotPriority } from "./webglContextPool";

/**
 * The scene of one pane of the window: resolves what the pane's context shows, and puts its backdrop beside the pane.
 * A pane whose context shows no scene renders its children alone.
 */
export function SessionPaneScene({ hub, context, baseline, systemDark, reducedMotion, withPreview, visible, observing, focused, paletteKey, markVisible, children }: {
  hub: ScenesHub; context: SceneContext; baseline: SceneBaseline; systemDark: boolean; reducedMotion: boolean;
  markVisible: (key: string) => () => void;
  /** The pane in front shows the picker's preview; the others their saved appearance. */
  withPreview: boolean;
  visible: boolean; observing: boolean; focused: boolean; paletteKey: string; children: ReactNode;
}) {
  const effective = useEffectiveAppearance(hub, context, baseline, systemDark, reducedMotion, withPreview);
  const key = sceneContextKey(context), reports = visible && observing && focused && hub.getSnapshot().active;
  useEffect(() => reports ? markVisible(key) : undefined, [reports, key, markVisible]);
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
  // The children keep their place in this fragment whatever the first one is: React keeps them mounted.
  return <>
    {effective.scene ? <PaneScene scene={effective.scene} effective={effective} visible={visible} observing={observing} focused={focused} focusedAt={focusedAt} paletteKey={paletteKey} priority={priority} /> : null}
    {children}
  </>;
}

// The backdrop of a pane, and the marks of its scene on the element that holds both (the content of the tab): the
// stylesheet makes the surfaces of the pane translucent under `[data-has-scene="true"]`, with the opacities set there.
// Everything is taken back when the scene goes, and the element is as it was.
function PaneScene({ scene, effective, visible, observing, focused, focusedAt, paletteKey, priority }: {
  scene: Scene; effective: EffectiveAppearance; visible: boolean; observing: boolean; focused: boolean; focusedAt: number;
  paletteKey: string; priority?: SceneSlotPriority;
}) {
  const { t } = useShellLanguage();
  const said = useRef(false);
  const backdrop = useRef<HTMLDivElement>(null);
  const tone = scene.appearance.tone, theme = effective.theme;
  const { timelineOpacity, promptOpacity, promptBlur } = effective;
  useLayoutEffect(() => {
    const host = backdrop.current?.parentElement;
    if (!host) return;
    host.dataset.hasScene = "true"; host.dataset.sceneTone = tone; host.dataset.sceneTheme = theme;
    const variables = sceneSurfaceVariables({ timelineOpacity, promptOpacity, promptBlur });
    for (const [name, value] of Object.entries(variables)) host.style.setProperty(name, value);
    return () => {
      delete host.dataset.hasScene; delete host.dataset.sceneTone; delete host.dataset.sceneTheme;
      for (const name of Object.keys(variables)) host.style.removeProperty(name);
    };
  }, [tone, theme, timelineOpacity, promptOpacity, promptBlur]);
  return <SceneBackdrop rootRef={backdrop} scene={scene} visible={visible} observing={observing} paused={effective.animationsPaused} priority={priority ?? (focused ? "focused" : "visible")}
    focusedAt={focusedAt} theme={theme} paletteKey={paletteKey}
    onDegraded={() => {
      if (said.current) return;
      said.current = true;
      showToast({ message: t("Scene animation paused to keep CodeAlta responsive."), intent: "none", icon: "pause", timeout: 6000 }, "scene-degraded");
    }} />;
}
