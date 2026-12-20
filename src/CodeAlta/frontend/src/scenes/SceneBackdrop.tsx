// The picture behind a pane: the fill and the image of its scene, and its shader on a canvas of the pool when the pane
// is visible and the scene animates. A shader that cannot run (paused, waiting for a context, failed to compile, lost)
// leaves the picture; a scene that is only a shader then shows its thumbnail. Mounted only when a scene is shown.
import { useEffect, useLayoutEffect, useRef, useState, type CSSProperties, type RefObject } from "react";
import { precheckSceneShader } from "./sceneShaderPrecheck";
import { createSceneRenderer, loadSceneTextures, presetShaderBody, readScenePalette, releaseSceneTexture, sceneFragmentSource, type ScenePalette, type SceneRenderer } from "./sceneShaderRuntime";
import type { Scene } from "./sceneTypes";
import { backingSize, sceneContextPool, type SceneContextPool, type SceneSlotPriority } from "./webglContextPool";

/** What the shader of the backdrop is doing, on the root for the stylesheet and the tests. */
export type SceneShaderState = "none" | "static" | "loading" | "running" | "failed" | "degraded";

let nextBackdropId = 0;

export function SceneBackdrop({ scene, visible, observing, paused, priority, focusedAt = 0, theme, paletteKey, onDegraded, pool = sceneContextPool, rootRef }: {
  scene: Scene;
  /** Whether the pane is on screen; a hidden one gives its context back after a moment. */
  visible: boolean;
  /** Whether the pane is looked at (not behind Settings, in the workspace view). */
  observing: boolean;
  /** The animations are paused by the motion setting or by the user. */
  paused: boolean;
  priority: SceneSlotPriority;
  /** When the pane was last focused: the pool serves the most recent first. */
  focusedAt?: number;
  theme: "dark" | "light";
  /** Changes when the palette of the window does: the shader reads its colors again. */
  paletteKey: string;
  /** The window could not keep up: the pool paused the scene, and the layer says so. */
  onDegraded?: () => void;
  /** The pool of the window; the tests give their own. */
  pool?: () => SceneContextPool;
  /** The element of the backdrop, for what marks the element that holds it. */
  rootRef?: RefObject<HTMLDivElement | null>;
}) {
  const ownRoot = useRef<HTMLDivElement>(null);
  const root = rootRef ?? ownRoot;
  const canvas = useRef<HTMLCanvasElement>(null);
  const [documentVisible, setDocumentVisible] = useState(() => typeof document === "undefined" || document.visibilityState !== "hidden");
  const [shaderState, setShaderState] = useState<SceneShaderState>(scene.shader ? "static" : "none");
  const [failure, setFailure] = useState<string | null>(null);
  // Whether the running shader was given the picture of the scene: a composite one then paints it in its place.
  const [shaderHasImage, setShaderHasImage] = useState(false);
  // A canvas whose context the pool freed is replaced: the next context is made on a fresh element.
  const [canvasGeneration, setCanvasGeneration] = useState(0);
  const palette = useRef<ScenePalette | null>(null);
  const size = useRef({ width: 1, height: 1, dpr: 1 });
  const renderer = useRef<SceneRenderer | null>(null);
  const latest = useRef({ onDegraded }); latest.current = { onDegraded };
  const [id] = useState(() => `scene-backdrop-${++nextBackdropId}`);

  useEffect(() => {
    const change = () => setDocumentVisible(document.visibilityState !== "hidden");
    document.addEventListener("visibilitychange", change);
    return () => document.removeEventListener("visibilitychange", change);
  }, []);

  // The colors of the window, read when its palette changes: the shader tints with them.
  useLayoutEffect(() => {
    if (root.current) palette.current = readScenePalette(root.current, theme === "dark");
  }, [paletteKey, theme]);

  const shader = scene.shader;
  const imageUrl = scene.image?.url ?? null, shaderUrl = shader?.shaderUrl ?? null, maskUrl = shader?.maskUrl ?? null, hasShader = shader !== null;
  // Another scene, or the same one whose files the host now serves at other addresses (the host answered after the
  // start, the shader was approved): it compiles again, with its own files, and a failure of before is forgotten.
  useEffect(() => { setFailure(null); setShaderState(hasShader ? "static" : "none"); }, [scene.ref, scene.contentStamp, imageUrl, shaderUrl, maskUrl, hasShader]);
  const shaderPossible = !!shader && scene.trusted && failure === null;
  const shown = visible && observing && documentVisible;

  // The backing canvas follows the size of the pane, capped: the browser upscales it.
  useLayoutEffect(() => {
    const element = root.current;
    if (!element || !shaderPossible) return;
    const measure = () => {
      const box = element.getBoundingClientRect();
      size.current = backingSize(box.width || element.clientWidth || 1, box.height || element.clientHeight || 1, window.devicePixelRatio || 1);
      const target = canvas.current;
      if (target && (target.width !== size.current.width || target.height !== size.current.height)) { target.width = size.current.width; target.height = size.current.height; }
    };
    measure();
    const observer = new ResizeObserver(measure);
    observer.observe(element);
    return () => observer.disconnect();
  }, [shaderPossible, canvasGeneration]);

  // One registration with the pool per scene while the backdrop is mounted; the pool decides when the context is
  // given and taken (hidden and paused panes keep it a moment). StrictMode mounts twice and cleans up each time.
  const registered = useRef(false);
  useEffect(() => {
    if (!shaderPossible || !shader || !canvas.current) return;
    // The files are read once per context the pool gives. A context that is taken back, or another one that is given,
    // stops the reads of the one before: nothing they decoded is uploaded to a context that is not theirs.
    let grant: AbortController | null = null;
    let compiled: SceneRenderer | null = null;
    const dispose = () => { grant?.abort(); grant = null; compiled?.dispose(); compiled = null; renderer.current = null; };
    const leave = pool().register({
      id, canvas: () => canvas.current, priority, focusedAt, fps: shader.fps, paused, visible: shown,
      onGranted: gl => {
        dispose();
        const { signal } = grant = new AbortController();
        setShaderState("loading");
        void (async () => {
          const body = shader.preset === "custom" ? await fetchShaderBody(shaderUrl, signal) : presetShaderBody(shader.preset);
          if (signal.aborted) return;
          if (typeof body !== "string") { if (body) { setFailure(body.error); setShaderState("failed"); } return; }
          const [image, mask] = await loadSceneTextures(imageUrl, maskUrl, signal);
          if (signal.aborted || gl.isContextLost()) { releaseSceneTexture(image); releaseSceneTexture(mask); return; }
          if (shader.mode === "composite" && imageUrl && !image) {
            releaseSceneTexture(mask);
            setFailure("The backdrop image of this scene could not be loaded.");
            setShaderState("failed");
            return;
          }
          const made = createSceneRenderer(gl, { shader, fragmentSource: sceneFragmentSource(body, shader.uniforms), image, imagePosition: scene.image?.position ?? "50% 50%",
            imageFit: scene.image?.fit ?? "cover", mask });
          if (!("draw" in made)) { setFailure(made.error); setShaderState("failed"); return; }
          compiled = made;
          renderer.current = compiled;
          setShaderHasImage(made.hasImage);
          setShaderState("running");
        })();
      },
      onRevoked: () => { dispose(); setCanvasGeneration(generation => generation + 1); setShaderState(state => state === "failed" || state === "degraded" ? state : "static"); },
      onFrame: (_gl, time) => { renderer.current?.draw(time + shader.stillTime, palette.current ?? fallbackPalette(theme), size.current.dpr); },
      onDegraded: () => { setShaderState("degraded"); latest.current.onDegraded?.(); },
    });
    registered.current = true;
    return () => { registered.current = false; leave(); dispose(); };
    // The registration follows the scene and the addresses of its files; what changes between its frames is updated below.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [shaderPossible, scene.ref, scene.contentStamp, imageUrl, shaderUrl, maskUrl, pool, id]);
  // What changes between frames, and the fresh canvas after a revoke: the pool arbitrates again and draws on it.
  useEffect(() => {
    if (registered.current) pool().update(id, { priority, focusedAt, fps: shader?.fps ?? 30, paused, visible: shown });
  }, [pool, id, priority, focusedAt, shader?.fps, paused, shown, canvasGeneration]);

  const running = shaderState === "running" && shown && !paused;
  // A composite shader paints the picture itself once it has it; without it (a vector picture) the picture stays below.
  const compositeHidesImage = running && shader?.mode === "composite" && shaderHasImage;
  const image = scene.image?.url && !compositeHidesImage ? scene.image : null;
  const thumbnailFallback = !scene.image?.url && !scene.fill && !running ? scene.previewUrl : null;
  // Artwork whose tone opposes the theme gets a wash of the theme's background, so that the cards stay readable.
  const veil = scene.appearance.tone !== "adaptive" && scene.appearance.tone !== theme;
  const style = { "--scene-fill": scene.fill ?? "var(--bg)" } as CSSProperties;
  const filter = image && image.blur > 0 ? `blur(${image.blur}px)` : undefined;
  return <div ref={root} className="scene-backdrop" data-tone={scene.appearance.tone} data-veil={veil ? "on" : undefined} data-shader={shaderState} data-scene={scene.ref}
    title={failure ?? undefined} style={style} aria-hidden="true">
    {image && (image.fit === "tile"
      ? <div className="scene-backdrop-tile" style={{ backgroundImage: `url("${image.url}")`, backgroundPosition: image.position, opacity: image.opacity, filter }} />
      : <img className="scene-backdrop-image" src={image.url!} alt="" decoding="async" draggable={false} style={{ objectFit: image.fit, objectPosition: image.position, opacity: image.opacity, filter }} />)}
    {thumbnailFallback && <img className="scene-backdrop-image scene-backdrop-thumbnail" src={thumbnailFallback} alt="" decoding="async" draggable={false} />}
    {shaderPossible && shader && <canvas key={canvasGeneration} ref={canvas} className="scene-backdrop-canvas" data-mode={shader.mode} width={1} height={1}
      style={{ mixBlendMode: shader.mode === "overlay" && shader.blendMode !== "normal" ? shader.blendMode : undefined, opacity: running ? shader.opacity : 0 }} />}
  </div>;
}

// The body of a custom shader, checked as the host checks it; null when the read was abandoned.
async function fetchShaderBody(url: string | null, signal: AbortSignal): Promise<string | { error: string } | null> {
  if (!url) return { error: "The shader of this scene waits for approval." };
  try {
    const response = await fetch(url, { signal, credentials: "same-origin" });
    if (!response.ok) return { error: `The shader could not be read (${response.status}).` };
    const source = await response.text();
    const check = precheckSceneShader(source);
    return check.ok ? source : { error: check.errors.join(" ") };
  } catch (error) { return signal.aborted ? null : { error: error instanceof Error ? error.message : "The shader could not be read." }; }
}

const fallbackPalette = (theme: "dark" | "light"): ScenePalette => theme === "dark"
  ? { bg: [0.11, 0.13, 0.15], panel: [0.15, 0.16, 0.19], accent: [0.3, 0.56, 0.94], text: [0.96, 0.97, 0.98], isDark: true }
  : { bg: [0.96, 0.97, 0.98], panel: [1, 1, 1], accent: [0.18, 0.45, 0.82], text: [0.11, 0.13, 0.15], isDark: false };
