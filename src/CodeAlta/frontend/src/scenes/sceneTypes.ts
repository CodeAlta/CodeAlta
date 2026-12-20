// The frontend view of session scenes: the DTOs of the `scenes` RPC service read into plain, normalized values, and
// the layers of scoped appearance the resolver combines. Pure data: nothing here touches the DOM or the host.
import type { SceneGlobalPreferencesDto, SceneItemDto, SceneResolveResponse, ScopedAppearanceDto } from "#neoastra";

/** Where a scene comes from. */
export type SceneScopeName = "builtin" | "global" | "space" | "project" | "skill";
/** The catalog categories of the picker. */
export type SceneCategory = "scenic" | "illustrated" | "shader" | "minimal" | "custom";
/** The visual luminance a scene declares of itself. */
export type SceneTone = "dark" | "light" | "adaptive";
/** How scene shaders animate: with the system (reduced motion pauses them), always, or never. */
export type SceneMotion = "auto" | "on" | "off";
export const sceneMotions: readonly SceneMotion[] = ["auto", "on", "off"];
/** The audited built-in shader presets, and `custom` for a `.frag` file of the scene. */
export const builtInShaderPresets = ["aurora", "rain", "embers", "glow-mask", "caustics", "starfield", "waves", "petals", "mesh", "topographic", "vignette-glow"] as const;
export type BuiltInShaderPreset = typeof builtInShaderPresets[number];
export type ShaderPreset = BuiltInShaderPreset | "custom";
export type SceneImageFit = "cover" | "contain" | "fill" | "tile";
export type SceneBlendMode = "normal" | "screen" | "plus-lighter" | "soft-light";
export type SceneShaderMode = "overlay" | "composite";

/** The sentinel that disables a scene at a scope: distinct from null, which inherits from the scope above. */
export const sceneNone = "none";
/** Where the window keeps the scene of its last start, so that the backdrop is there before the host answers. */
export const sceneWarmCacheKey = "codealta.desktop.scene.v1";

export const minimumTimelineOpacity = 30;
export const minimumPromptOpacity = 45;
export const maximumOpacity = 100;
/** The safe defaults of each theme: the muted text of Blueprint keeps 4.5:1 over any artwork at these. */
export const defaultDarkTimelineOpacity = 84;
export const defaultDarkPromptOpacity = 88;
export const defaultLightTimelineOpacity = 90;
export const defaultLightPromptOpacity = 92;
/** Below these the readability hint of the settings shows. */
export const readabilityFloorDark = 65;
export const readabilityFloorLight = 82;
export const defaultPromptBlur = 8;

export type SceneUniform = Readonly<{ name: string; kind: "float" | "vec2" | "vec3" | "color"; numbers: readonly number[] | null; color: string | null }>;

export type SceneImageLayer = Readonly<{ url: string | null; fit: SceneImageFit; position: string; opacity: number; blur: number }>;

export type SceneShaderLayer = Readonly<{
  preset: ShaderPreset; mode: SceneShaderMode; shaderUrl: string | null; maskUrl: string | null; blendMode: SceneBlendMode;
  speed: number; intensity: number; opacity: number; fps: 15 | 24 | 30 | 60; stillTime: number; uniforms: readonly SceneUniform[];
}>;

/** A scene of the catalog, as the picker lists it and the backdrop draws it. */
export type Scene = Readonly<{
  ref: string; id: string; scope: SceneScopeName; scopeOwner: string | null;
  editable: boolean; inherited: boolean;
  /** False for a custom shader the user has not approved yet: its shader is not served, and the scene is not shown. */
  trusted: boolean;
  customShaderSha256: string | null; contentStamp: string;
  name: string; description: string | null; author: string | null; category: SceneCategory; tags: readonly string[];
  fill: string | null; previewUrl: string | null;
  appearance: Readonly<{ preferredTheme: "dark" | "light" | null; preferredDarker: boolean | null; preferredColorScheme: string | null; tone: SceneTone }>;
  surface: Readonly<{ timelineOpacity: number | null; promptOpacity: number | null; promptBlur: number }>;
  image: SceneImageLayer | null;
  shader: SceneShaderLayer | null;
  /** Whether the scene has a shader layer, built-in or custom. */
  animated: boolean;
}>;

/** The appearance a space, a project or a repository sets: every property null inherits from the scope above. */
export type ScopedAppearance = Readonly<{
  scene: string | null; matchSceneTheme: boolean | null; theme: "dark" | "light" | "system" | null; darker: boolean | null;
  colorScheme: string | null; timelineOpacity: number | null; promptOpacity: number | null;
}>;
export const emptyScopedAppearance: ScopedAppearance = Object.freeze({ scene: null, matchSceneTheme: null, theme: null, darker: null, colorScheme: null, timelineOpacity: null, promptOpacity: null });

/** The global scene preferences of `preferences.json`. */
export type GlobalScenePreferences = Readonly<{ scene: string; matchSceneTheme: boolean; motion: SceneMotion; customOpacity: boolean; timelineOpacity: number; promptOpacity: number }>;
export const defaultGlobalScenePreferences: GlobalScenePreferences = Object.freeze({ scene: sceneNone, matchSceneTheme: true, motion: "auto", customOpacity: false,
  timelineOpacity: defaultDarkTimelineOpacity, promptOpacity: defaultDarkPromptOpacity });

/** What the picker shows in the window while it is open, over every saved layer; nothing of it is written. */
export type ScenePreview = Readonly<{
  /** A scene ref, `none`, or null to leave the saved selection as it is. */
  scene: string | null; matchSceneTheme?: boolean | null; motion?: SceneMotion | null; timelineOpacity?: number | null; promptOpacity?: number | null;
}>;

/** The layers of one context (a space, a project, a session), as `scenes.resolve` answers and the picker adds. */
export type SceneLayers = Readonly<{
  global: GlobalScenePreferences;
  space: ScopedAppearance | null;
  projectUser: ScopedAppearance | null;
  /** The appearance of the repository above a sub-project: user-level, read-only here. */
  projectInherited: ScopedAppearance | null;
  /** The `[appearance]` of `.alta/config.toml`; applied only once approved. */
  projectRepo: ScopedAppearance | null;
  projectRepoApproved: boolean;
  projectRepoDigest: string | null;
  sessionPreview: string | null;
  pickerPreview: ScenePreview | null;
  revisions: Readonly<{ global: string | null; space: string | null; projectUser: string | null; projectRepo: string | null }>;
}>;

export const emptySceneLayers: SceneLayers = Object.freeze({ global: defaultGlobalScenePreferences, space: null, projectUser: null, projectInherited: null, projectRepo: null,
  projectRepoApproved: false, projectRepoDigest: null, sessionPreview: null, pickerPreview: null, revisions: Object.freeze({ global: null, space: null, projectUser: null, projectRepo: null }) });

/** A scope of the cascade, highest first; `baseline` is the global theme of the window, which every match beats. */
export type SceneSource = "picker" | "session" | "project-user" | "project-inherited" | "project-repo" | "space" | "global" | "scene" | "baseline" | "none";

/** Why a configured scene is not shown. */
export type UnresolvedReason = "missing" | "approval_required" | "invalid";

/** The appearance one pane shows: what every layer resolves to, property by property. */
export type EffectiveAppearance = Readonly<{
  scene: Scene | null;
  sceneRef: string | null;
  sceneSource: SceneSource;
  unresolvedRef: Readonly<{ ref: string; reason: UnresolvedReason; source: SceneSource }> | null;
  /** A repository declares an appearance that waits for the user's approval. */
  repoApprovalPending: boolean;
  theme: "dark" | "light";
  darker: boolean;
  colorScheme: string;
  matchSceneTheme: boolean;
  motion: SceneMotion;
  animationsPaused: boolean;
  customOpacity: boolean;
  timelineOpacity: number;
  promptOpacity: number;
  promptBlur: number;
  sources: Readonly<{ theme: SceneSource; darker: SceneSource; colorScheme: SceneSource; timelineOpacity: SceneSource; promptOpacity: SceneSource; matchSceneTheme: SceneSource }>;
}>;

const text = (value: unknown, maximum: number): string | null => typeof value === "string" && value.length > 0 && value.length <= maximum ? value : null;
const finite = (value: unknown, minimum: number, maximum: number, fallback: number): number =>
  typeof value === "number" && Number.isFinite(value) ? Math.min(maximum, Math.max(minimum, value)) : fallback;
const integerIn = (value: unknown, minimum: number, maximum: number): number | null =>
  typeof value === "number" && Number.isInteger(value) && value >= minimum && value <= maximum ? value : null;
const oneOf = <T extends string>(value: unknown, choices: readonly T[], fallback: T): T => choices.includes(value as T) ? value as T : fallback;

const categories: readonly SceneCategory[] = ["scenic", "illustrated", "shader", "minimal", "custom"];
const scopes: readonly SceneScopeName[] = ["builtin", "global", "space", "project", "skill"];
const fits: readonly SceneImageFit[] = ["cover", "contain", "fill", "tile"];
const blends: readonly SceneBlendMode[] = ["normal", "screen", "plus-lighter", "soft-light"];
const frameRates = [15, 24, 30, 60] as const;

/** Whether a text is a scene motion choice. */
export const isSceneMotion = (value: unknown): value is SceneMotion => sceneMotions.includes(value as SceneMotion);

/** Reads a scene as the host lists it; what is out of bounds takes its default. */
export function readScene(item: SceneItemDto): Scene {
  const shader = item.shader;
  const uniforms: SceneUniform[] = [];
  for (const uniform of shader?.uniforms ?? []) {
    if (uniforms.length === 8 || !text(uniform.name, 34)) continue;
    const kind = oneOf(uniform.kind, ["float", "vec2", "vec3", "color"] as const, "float");
    uniforms.push({ name: uniform.name, kind, numbers: uniform.numbers ? uniform.numbers.filter(Number.isFinite).slice(0, 3) : null, color: text(uniform.color, 7) });
  }
  const preset = shader ? (shader.preset === "custom" || builtInShaderPresets.includes(shader.preset as BuiltInShaderPreset) ? shader.preset as ShaderPreset : null) : null;
  const preferredTheme = item.appearance.preferredTheme === "dark" || item.appearance.preferredTheme === "light" ? item.appearance.preferredTheme : null;
  const tone = oneOf(item.appearance.tone, ["dark", "light", "adaptive"] as const, preferredTheme ?? "adaptive");
  return {
    ref: item.ref, id: item.id, scope: oneOf(item.scope, scopes, "global"), scopeOwner: text(item.scopeOwner, 128),
    editable: item.editable === true, inherited: item.inherited === true, trusted: item.trusted === true,
    customShaderSha256: text(item.customShaderSha256, 64), contentStamp: typeof item.contentStamp === "string" ? item.contentStamp : "",
    name: text(item.name, 64) ?? item.id, description: text(item.description, 280), author: text(item.author, 64),
    category: oneOf(item.category, categories, "custom"), tags: Array.isArray(item.tags) ? item.tags.filter(tag => text(tag, 32)).slice(0, 12) : [],
    fill: text(item.fill, 512), previewUrl: text(item.previewUrl, 2048),
    appearance: { preferredTheme, preferredDarker: typeof item.appearance.preferredDarker === "boolean" ? item.appearance.preferredDarker : null,
      preferredColorScheme: text(item.appearance.preferredColorScheme, 72), tone },
    surface: { timelineOpacity: integerIn(item.surface.timelineOpacity, minimumTimelineOpacity, maximumOpacity),
      promptOpacity: integerIn(item.surface.promptOpacity, minimumPromptOpacity, maximumOpacity), promptBlur: integerIn(item.surface.promptBlur, 0, 16) ?? defaultPromptBlur },
    image: item.image ? { url: text(item.image.url, 2048), fit: oneOf(item.image.fit, fits, "cover"), position: text(item.image.position, 48) ?? "50% 50%",
      opacity: finite(item.image.opacity, 0, 1, 1), blur: integerIn(item.image.blur, 0, 24) ?? 0 } : null,
    shader: shader && preset ? { preset, mode: shader.mode === "composite" ? "composite" : "overlay", shaderUrl: text(shader.shaderUrl, 2048), maskUrl: text(shader.maskUrl, 2048),
      blendMode: oneOf(shader.blendMode, blends, "normal"), speed: finite(shader.speed, 0, 4, 0.75), intensity: finite(shader.intensity, 0, 2, 0.8),
      opacity: finite(shader.opacity, 0.05, 1, 1), fps: frameRates.includes(shader.fps as 15 | 24 | 30 | 60) ? shader.fps as 15 | 24 | 30 | 60 : 30, stillTime: finite(shader.stillTime, 0, 600, 2), uniforms } : null,
    animated: !!(shader && preset),
  };
}

/** Reads a scoped appearance; null for one that sets nothing. */
export function readScopedAppearance(dto: ScopedAppearanceDto | null | undefined): ScopedAppearance | null {
  if (!dto) return null;
  const value: ScopedAppearance = {
    scene: text(dto.scene, 256), matchSceneTheme: typeof dto.matchSceneTheme === "boolean" ? dto.matchSceneTheme : null,
    theme: dto.theme === "dark" || dto.theme === "light" || dto.theme === "system" ? dto.theme : null,
    darker: typeof dto.darker === "boolean" ? dto.darker : null, colorScheme: text(dto.colorScheme, 72),
    timelineOpacity: integerIn(dto.timelineOpacity, minimumTimelineOpacity, maximumOpacity), promptOpacity: integerIn(dto.promptOpacity, minimumPromptOpacity, maximumOpacity),
  };
  return isEmptyAppearance(value) ? null : value;
}

/** Whether a scoped appearance sets nothing. */
export function isEmptyAppearance(value: ScopedAppearance | null | undefined): boolean {
  return !value || Object.values(value).every(property => property === null);
}

/** Reads the global preferences; the defaults for what is missing. */
export function readGlobalScenePreferences(dto: SceneGlobalPreferencesDto | null | undefined): GlobalScenePreferences {
  if (!dto) return defaultGlobalScenePreferences;
  return { scene: text(dto.scene, 256) ?? sceneNone, matchSceneTheme: dto.matchSceneTheme !== false, motion: isSceneMotion(dto.motion) ? dto.motion : "auto",
    customOpacity: dto.customOpacity === true, timelineOpacity: integerIn(dto.timelineOpacity, minimumTimelineOpacity, maximumOpacity) ?? defaultDarkTimelineOpacity,
    promptOpacity: integerIn(dto.promptOpacity, minimumPromptOpacity, maximumOpacity) ?? defaultDarkPromptOpacity };
}

/** Reads the layers `scenes.resolve` answers with; the picker preview is added by the window. */
export function readSceneLayers(reply: SceneResolveResponse, pickerPreview: ScenePreview | null = null): SceneLayers {
  return {
    global: readGlobalScenePreferences(reply.global), space: readScopedAppearance(reply.space), projectUser: readScopedAppearance(reply.projectUser),
    projectInherited: readScopedAppearance(reply.projectInherited), projectRepo: readScopedAppearance(reply.projectRepo),
    projectRepoApproved: reply.projectRepoApproved === true, projectRepoDigest: text(reply.projectRepoDigest, 128), sessionPreview: text(reply.sessionPreview, 256), pickerPreview,
    revisions: { global: text(reply.globalRevision, 128), space: text(reply.spaceRevision, 128), projectUser: text(reply.projectUserRevision, 128), projectRepo: text(reply.projectRepoRevision, 128) },
  };
}

/** The scoped appearance as the host takes it. */
export function toScopedAppearanceDto(value: ScopedAppearance | null): ScopedAppearanceDto | null {
  return value && !isEmptyAppearance(value) ? { ...value } : null;
}

// Project and space also accept a context-relative alias; a skill always names its owner.
const idText = "[a-z0-9][a-z0-9._-]{0,63}", ownerText = "[A-Za-z0-9][A-Za-z0-9._-]{0,127}";
const refPattern = new RegExp(`^(?:(?:builtin|global):${idText}|skill:${ownerText}/${idText}|(?:project|space):(?:${ownerText}/)?${idText})$`, "u");

/** Whether a text is `none` or a qualified scene reference. */
export function isSceneValue(value: string | null | undefined): value is string {
  return value === sceneNone || isSceneRef(value);
}

/** Whether a text is a qualified scene reference (`builtin:<id>`, `space:<space>/<id>`...). */
export function isSceneRef(value: string | null | undefined): value is string {
  return typeof value === "string" && refPattern.test(value) && !value.endsWith(".") && !value.includes("..");
}

/** The scope a reference names; null for anything else. */
export function sceneRefScope(ref: string): SceneScopeName | null {
  return isSceneRef(ref) ? ref.slice(0, ref.indexOf(":")) as SceneScopeName : null;
}

/** Index canonical references and context-relative aliases in host order (the nearest project wins). */
export function sceneReferenceMap(scenes: readonly Scene[], projectId: string | null): ReadonlyMap<string, Scene> {
  const refs = new Map<string, Scene>();
  const add = (ref: string, scene: Scene) => { if (!refs.has(ref)) refs.set(ref, scene); };
  for (const scene of scenes) {
    add(scene.ref.toLowerCase(), scene);
    if (scene.scope === "project" || scene.scope === "space") add(`${scene.scope}:${scene.id}`, scene);
    if (scene.scope === "project" && projectId) add(`project:${projectId.toLowerCase()}/${scene.id}`, scene);
  }
  return refs;
}

/**
 * What the window keeps of a scene for its next start: its name, its fill, the appearance and the surfaces it asks
 * for. Never the addresses of its files, which the host gives for one run, nor its shader or whether it was approved:
 * the picture, the shader and the approval are the ones the host of that start answers with.
 */
export function sceneWithoutAssets(scene: Scene): Scene {
  // A fill from storage must not fetch a file, even if an old cache contains a CSS URL.
  const fill = scene.fill && /^(?:#[0-9a-f]{3,8}|(?:linear|radial)-gradient\([#0-9a-f.,%\s()deg+-]+\))$/iu.test(scene.fill) ? scene.fill : null;
  return { ...scene, fill, trusted: true, customShaderSha256: null, previewUrl: null, image: null, shader: null, animated: false };
}
