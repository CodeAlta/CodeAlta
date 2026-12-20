// Disposable page: one built-in scene at a time, drawn by the backdrop of the window under the theme and the color
// scheme the scene asks for. The clock of its pool stands still: a frame is drawn when the test asks for one, at the
// still time of the scene, so that what is captured is the same on every run.
import { useState } from "react";
import { flushSync } from "react-dom";
import { createRoot } from "react-dom/client";
import { colorSchemeOf, defaultColorScheme, schemePalette, showAppearance } from "../colorSchemes";
import { SceneBackdrop } from "./SceneBackdrop";
import { readScene, type Scene } from "./sceneTypes";
import { browserScenePlatform, type SceneClient, type SceneContextPool } from "./webglContextPool";

/** The size of the page of a picture, and of the thumbnail made of it. */
const stage = { width: 1280, height: 720 }, thumbnail = { width: 480, height: 270 };

/** A `scene.json` of the repository, as far as the page reads it. */
type Descriptor = Readonly<{
  name: string; description?: string; author?: string; category?: string; tags?: readonly string[]; preview?: string; fill?: string;
  appearance?: Readonly<{ preferredTheme?: string; preferredDarker?: boolean; preferredColorScheme?: string; tone?: string }>;
  surface?: Readonly<{ timelineOpacity?: number; promptOpacity?: number; promptBlur?: number }>;
  image?: Readonly<{ src: string; fit?: string; position?: string; opacity?: number; blur?: number }>;
  shader?: Readonly<{ preset: string; mode?: string; src?: string; mask?: string; blendMode?: string; speed?: number; intensity?: number; opacity?: number; fps?: number; stillTime?: number;
    uniforms?: Readonly<Record<string, number | readonly number[] | string>> }>;
}>;

/** What a drawn frame holds: how much of it the shader touched and how much it painted opaque, its darkest and brightest pixel, and how far it is from the picture of the scene, upright and upside down. */
type Frame = Readonly<{ width: number; height: number; covered: number; opaque: number; darkest: number; brightest: number; upright: number | null; flipped: number | null }>;

// The scene as the host lists it, its files served beside the page under `scenes/<id>/`; what a descriptor leaves out takes the default of the host.
function listed(id: string, descriptor: Descriptor, stamp: string): Scene {
  const file = (name: string | undefined) => name ? `scenes/${id}/${name}?v=${stamp}` : null;
  const shader = descriptor.shader;
  const uniforms = Object.entries(shader?.uniforms ?? {}).map(([name, value]) => typeof value === "string" ? { name, kind: "color", numbers: null, color: value }
    : typeof value === "number" ? { name, kind: "float", numbers: [value], color: null } : { name, kind: value.length === 2 ? "vec2" : "vec3", numbers: value, color: null });
  const preferredTheme = descriptor.appearance?.preferredTheme ?? null;
  return readScene({
    ref: `builtin:${id}`, id, scope: "builtin", scopeOwner: null, editable: false, inherited: false, trusted: true, customShaderSha256: null, contentStamp: stamp,
    name: descriptor.name, description: descriptor.description ?? null, author: descriptor.author ?? null, category: descriptor.category ?? "custom", tags: descriptor.tags ?? [],
    fill: descriptor.fill ?? null, previewUrl: file(descriptor.preview),
    appearance: { preferredTheme, preferredDarker: descriptor.appearance?.preferredDarker ?? null, preferredColorScheme: descriptor.appearance?.preferredColorScheme ?? null,
      tone: descriptor.appearance?.tone ?? preferredTheme ?? "adaptive" },
    surface: { timelineOpacity: descriptor.surface?.timelineOpacity ?? null, promptOpacity: descriptor.surface?.promptOpacity ?? null, promptBlur: descriptor.surface?.promptBlur ?? 8 },
    image: descriptor.image ? { url: file(descriptor.image.src), fit: descriptor.image.fit ?? "cover", position: descriptor.image.position ?? "50% 50%",
      opacity: descriptor.image.opacity ?? 1, blur: descriptor.image.blur ?? 0 } : null,
    shader: shader ? { preset: shader.preset, mode: shader.mode ?? "overlay", shaderUrl: file(shader.src), maskUrl: file(shader.mask), blendMode: shader.blendMode ?? "normal",
      speed: shader.speed ?? 0.75, intensity: shader.intensity ?? 0.8, opacity: shader.opacity ?? 1, fps: shader.fps ?? 30, stillTime: shader.stillTime ?? 2, uniforms } : null,
  } as Parameters<typeof readScene>[0]);
}

// The pool of the page: a context for every backdrop at once, and no frame until one is asked for.
const clients = new Map<string, Readonly<{ client: SceneClient; gl: WebGLRenderingContext }>>();
const stillPool: SceneContextPool = {
  register(client) {
    const canvas = client.canvas();
    const gl = canvas ? browserScenePlatform.createContext(canvas) : null;
    if (!gl) return () => { /* No context was given. */ };
    clients.set(client.id, { client, gl });
    client.onGranted(gl);
    return () => { clients.delete(client.id); browserScenePlatform.loseContext(gl); };
  },
  update() { /* Nothing is arbitrated: every backdrop of the page has its context. */ },
  resume() { /* Never degraded. */ },
  state: () => ({ granted: [...clients.keys()], waiting: [], looping: false, degraded: false }),
  dispose() { clients.clear(); },
};
const pool = () => stillPool;

const luma = (red: number, green: number, blue: number) => (0.2126 * red + 0.7152 * green + 0.0722 * blue) / 255;

// A picture as rows of brightness, top row first, at the size of a small grid: enough to tell one picture from another.
const grid = { columns: 64, rows: 36 };
function brightnessOf(source: CanvasImageSource, width = grid.columns, height = grid.rows): Float32Array {
  const canvas = document.createElement("canvas");
  canvas.width = width; canvas.height = height;
  const context = canvas.getContext("2d", { willReadFrequently: true })!;
  context.imageSmoothingQuality = "high";
  context.drawImage(source, 0, 0, width, height);
  const pixels = context.getImageData(0, 0, width, height).data;
  return Float32Array.from({ length: width * height }, (_, index) => luma(pixels[index * 4], pixels[index * 4 + 1], pixels[index * 4 + 2]));
}
const distance = (left: Float32Array, right: Float32Array) => left.reduce((sum, value, index) => sum + Math.abs(value - right[index]), 0) / left.length;

// Draws the frame of every backdrop at the still time of its scene, and reads it back before the browser shows it.
// `pictureUrl` is the raster picture of the scene, when it has one: the frame is compared with it.
async function draw(pictureUrl: string | null): Promise<Frame | null> {
  let picture: HTMLImageElement | null = null;
  if (pictureUrl) { picture = new Image(); picture.src = pictureUrl; await picture.decode(); }
  let frame: Frame | null = null;
  for (const { client, gl } of clients.values()) {
    client.onFrame(gl, 0);
    const width = gl.drawingBufferWidth, height = gl.drawingBufferHeight;
    const pixels = new Uint8Array(width * height * 4);
    gl.readPixels(0, 0, width, height, gl.RGBA, gl.UNSIGNED_BYTE, pixels);
    let covered = 0, opaque = 0, darkest = 1, brightest = 0;
    // The frame as the same small grid, its rows turned: WebGL reads from the bottom row up.
    const cells = new Float32Array(grid.columns * grid.rows), counts = new Uint32Array(grid.columns * grid.rows);
    for (let y = 0; y < height; y++) for (let x = 0; x < width; x++) {
      const at = (y * width + x) * 4;
      const value = luma(pixels[at], pixels[at + 1], pixels[at + 2]);
      if (pixels[at + 3] > 0) covered++;
      if (pixels[at + 3] === 255) opaque++;
      if (value < darkest) darkest = value;
      if (value > brightest) brightest = value;
      const cell = Math.min(grid.rows - 1, Math.floor((height - 1 - y) * grid.rows / height)) * grid.columns + Math.min(grid.columns - 1, Math.floor(x * grid.columns / width));
      cells[cell] += value; counts[cell]++;
    }
    cells.forEach((value, index) => { cells[index] = value / Math.max(1, counts[index]); });
    let upright: number | null = null, flipped: number | null = null;
    if (picture) {
      const painted = brightnessOf(picture);
      const turned = Float32Array.from(painted, (_, index) => painted[(grid.rows - 1 - Math.floor(index / grid.columns)) * grid.columns + index % grid.columns]);
      upright = distance(cells, painted); flipped = distance(cells, turned);
    }
    frame = { width, height, covered: covered / (width * height), opaque: opaque / (width * height), darkest, brightest, upright, flipped };
  }
  return frame;
}

const bytesOf = (base64: string) => Uint8Array.from(atob(base64), character => character.charCodeAt(0));
const base64Of = async (blob: Blob) => { const bytes = new Uint8Array(await blob.arrayBuffer()); let text = ""; for (let at = 0; at < bytes.length; at += 0x8000) text += String.fromCharCode(...bytes.subarray(at, at + 0x8000)); return btoa(text); };

// A capture of the page at the size of a thumbnail.
async function reduced(capture: string): Promise<HTMLCanvasElement> {
  const bitmap = await createImageBitmap(new Blob([bytesOf(capture)], { type: "image/png" }), 0, 0, stage.width, stage.height, { resizeWidth: thumbnail.width, resizeHeight: thumbnail.height, resizeQuality: "high" });
  const canvas = document.createElement("canvas");
  canvas.width = thumbnail.width; canvas.height = thumbnail.height;
  canvas.getContext("2d")!.drawImage(bitmap, 0, 0);
  bitmap.close();
  return canvas;
}

/** The thumbnail of a capture of the page: WebP at the best quality that stays within the limit. */
async function encode(capture: string, maximumBytes: number): Promise<{ data: string; bytes: number; quality: number } | null> {
  const canvas = await reduced(capture);
  for (const quality of [0.95, 0.92, 0.9, 0.87, 0.84, 0.8, 0.76, 0.72, 0.68, 0.64, 0.6, 0.55, 0.5]) {
    const blob = await new Promise<Blob | null>(resolve => canvas.toBlob(resolve, "image/webp", quality));
    if (blob && blob.type === "image/webp" && blob.size <= maximumBytes) return { data: await base64Of(blob), bytes: blob.size, quality };
  }
  return null;
}

/** How far the thumbnail of a scene is from a capture of the page: the mean difference of brightness, and how the two vary together (1 for the same picture). */
async function compare(capture: string, previewUrl: string): Promise<{ difference: number; correlation: number; width: number; height: number }> {
  const preview = new Image();
  preview.src = previewUrl;
  await preview.decode();
  const columns = 96, rows = 54;
  const shown = brightnessOf(await reduced(capture), columns, rows), kept = brightnessOf(preview, columns, rows);
  const mean = (values: Float32Array) => values.reduce((sum, value) => sum + value, 0) / values.length;
  const shownMean = mean(shown), keptMean = mean(kept);
  let together = 0, shownSpread = 0, keptSpread = 0;
  shown.forEach((value, index) => { together += (value - shownMean) * (kept[index] - keptMean); shownSpread += (value - shownMean) ** 2; keptSpread += (kept[index] - keptMean) ** 2; });
  return { difference: distance(shown, kept), correlation: together / Math.max(1e-9, Math.sqrt(shownSpread * keptSpread)), width: preview.naturalWidth, height: preview.naturalHeight };
}

function Fixture() {
  const [shown, setShown] = useState<Readonly<{ scene: Scene; theme: "dark" | "light"; paletteKey: string }> | null>(null);
  Object.assign(window, { builtInScenes: {
    /** Shows a scene under the appearance it prefers; a scene that prefers none is shown in the dark default. */
    show: (id: string, descriptor: Descriptor, stamp: string) => flushSync(() => {
      const scene = listed(id, descriptor, stamp);
      const theme = scene.appearance.preferredTheme ?? "dark", scheme = scene.appearance.preferredColorScheme ?? defaultColorScheme;
      const variant = theme === "dark" && scene.appearance.preferredDarker ? "darker" : theme;
      showAppearance(document.documentElement, "bp6-dark", { theme, scheme, palette: schemePalette(colorSchemeOf(scheme), variant) });
      setShown({ scene, theme, paletteKey: `${scheme}-${variant}` });
    }),
    draw: () => draw(shown?.scene.image?.url && !/\.svg(\?|$)/u.test(shown.scene.image.url) ? shown.scene.image.url : null),
    encode, compare,
  } });
  return <div style={{ position: "absolute", left: 0, top: 0, width: stage.width, height: stage.height, overflow: "hidden" }}>
    {shown && <SceneBackdrop key={shown.scene.ref} scene={shown.scene} visible observing paused={false} priority="focused" theme={shown.theme} paletteKey={shown.paletteKey} pool={pool} />}
  </div>;
}

createRoot(document.getElementById("root")!).render(<Fixture />);
