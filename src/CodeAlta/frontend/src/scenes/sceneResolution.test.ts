import assert from "node:assert/strict";
import test from "node:test";
import { differsFromBaseline, opacityBelowReadable, releasesMatchOnManualChange, resolveEffectiveAppearance, sceneSurfaceVariables, selectedSceneValue, shownAppearanceOf,
  themeOpacityFloor, type ResolveSceneInput, type SceneBaseline } from "./sceneResolution";
import { defaultGlobalScenePreferences, emptySceneLayers, emptyScopedAppearance, isSceneRef, isSceneValue, readGlobalScenePreferences, readScene, readSceneLayers,
  readScopedAppearance, sceneRefScope, type Scene, type SceneLayers, type ScopedAppearance } from "./sceneTypes";

const scene = (ref: string, changes: Partial<Scene> = {}): Scene => ({
  ref, id: ref.slice(ref.lastIndexOf(":") + 1), scope: ref.slice(0, ref.indexOf(":")) as Scene["scope"], scopeOwner: null, editable: false, inherited: false, trusted: true,
  customShaderSha256: null, contentStamp: "1", name: ref, description: null, author: null, category: "scenic", tags: [], fill: "#102030", previewUrl: null,
  appearance: { preferredTheme: "dark", preferredDarker: true, preferredColorScheme: "kale", tone: "dark" },
  surface: { timelineOpacity: 82, promptOpacity: 86, promptBlur: 6 }, image: null, shader: null, animated: false, ...changes });
const catalog = new Map<string, Scene>([
  ["builtin:night-sky", scene("builtin:night-sky")],
  ["builtin:desert-dunes", scene("builtin:desert-dunes", { appearance: { preferredTheme: "light", preferredDarker: null, preferredColorScheme: "orange", tone: "light" }, surface: { timelineOpacity: 90, promptOpacity: 92, promptBlur: 8 } })],
  ["builtin:liquid-mesh", scene("builtin:liquid-mesh", { appearance: { preferredTheme: null, preferredDarker: null, preferredColorScheme: null, tone: "adaptive" }, surface: { timelineOpacity: null, promptOpacity: null, promptBlur: 8 }, animated: true })],
  ["global:neon", scene("global:neon", { trusted: false, animated: true })],
]);
const baseline: SceneBaseline = { theme: "light", darker: false, colorScheme: "blueprint" };
const scoped = (changes: Partial<ScopedAppearance>): ScopedAppearance => ({ ...emptyScopedAppearance, ...changes });
const resolve = (layers: Partial<SceneLayers>, changes: Partial<ResolveSceneInput> = {}) => resolveEffectiveAppearance({
  layers: { ...emptySceneLayers, ...layers }, baseline, systemDark: true, reducedMotion: false, scenesDisabled: false, lookup: ref => catalog.get(ref) ?? null, ...changes });
const global = (changes: Partial<SceneLayers["global"]>) => ({ ...defaultGlobalScenePreferences, ...changes });

test("without a scene nothing changes: the window keeps its theme, the surfaces are opaque floors, and no backdrop is asked for", () => {
  const effective = resolve({});
  assert.equal(effective.scene, null);
  assert.deepEqual([effective.sceneRef, effective.sceneSource, effective.unresolvedRef], [null, "none", null]);
  assert.deepEqual([effective.theme, effective.darker, effective.colorScheme], ["light", false, "blueprint"]);
  assert.deepEqual([effective.timelineOpacity, effective.promptOpacity, effective.promptBlur], [90, 92, 8]);
  assert.deepEqual(effective.sources, { theme: "baseline", darker: "baseline", colorScheme: "baseline", timelineOpacity: "baseline", promptOpacity: "baseline", matchSceneTheme: "global" });
  assert.equal(differsFromBaseline(effective, baseline, true), false);
  assert.equal(releasesMatchOnManualChange(effective), false);
});

test("the scene of each scope wins in order: picker, session, project (user), inherited repository, approved repository, space, global", () => {
  const layers: Partial<SceneLayers> = {
    global: global({ scene: "builtin:night-sky" }), space: scoped({ scene: "builtin:desert-dunes" }),
    projectRepo: scoped({ scene: "builtin:liquid-mesh" }), projectRepoApproved: true, projectInherited: scoped({ scene: "builtin:night-sky" }),
    projectUser: scoped({ scene: "builtin:desert-dunes" }), sessionPreview: "builtin:liquid-mesh", pickerPreview: { scene: "builtin:night-sky" } };
  assert.deepEqual([selectedSceneValue({ ...emptySceneLayers, ...layers }).source, resolve(layers).sceneRef], ["picker", "builtin:night-sky"]);
  const steps: [keyof SceneLayers, string][] = [["pickerPreview", "builtin:liquid-mesh"], ["sessionPreview", "builtin:desert-dunes"], ["projectUser", "builtin:night-sky"],
    ["projectInherited", "builtin:liquid-mesh"], ["projectRepo", "builtin:desert-dunes"], ["space", "builtin:night-sky"]];
  const remaining: Partial<SceneLayers> = { ...layers };
  for (const [layer, expected] of steps) {
    delete remaining[layer];
    assert.equal(resolve(remaining).sceneRef, expected, `without ${layer}`);
  }
  // The repository's scene counts only once approved: unapproved, it is skipped, and the pane says a review waits.
  const unapproved = resolve({ global: global({ scene: "builtin:night-sky" }), projectRepo: scoped({ scene: "builtin:desert-dunes" }), projectRepoApproved: false });
  assert.deepEqual([unapproved.sceneRef, unapproved.sceneSource, unapproved.repoApprovalPending], ["builtin:night-sky", "global", true]);
});

test("`none` at a scope stops the inheritance where null inherits, and the disabled window shows nothing whatever is set", () => {
  const withGlobal = { global: global({ scene: "builtin:night-sky" }) };
  assert.equal(resolve({ ...withGlobal, space: scoped({ scene: "none" }) }).scene, null);
  assert.equal(resolve({ ...withGlobal, space: scoped({ scene: "none" }) }).sceneSource, "none");
  assert.equal(resolve({ ...withGlobal, space: scoped({ scene: null, theme: "dark" }) }).sceneRef, "builtin:night-sky");
  assert.equal(resolve({ ...withGlobal, space: scoped({ scene: "none" }), projectUser: scoped({ scene: "builtin:desert-dunes" }) }).sceneRef, "builtin:desert-dunes");
  assert.equal(resolve({ ...withGlobal, pickerPreview: { scene: "none" } }).scene, null);
  const disabled = resolve(withGlobal, { scenesDisabled: true });
  assert.deepEqual([disabled.scene, disabled.unresolvedRef, disabled.theme], [null, null, "light"]);
});

test("a missing, invalid or unapproved reference shows no scene and says why, without breaking the rest of the appearance", () => {
  const missing = resolve({ global: global({ scene: "builtin:gone" }), space: scoped({ theme: "dark" }) });
  assert.deepEqual([missing.scene, missing.unresolvedRef], [null, { ref: "builtin:gone", reason: "missing", source: "global" }]);
  assert.deepEqual([missing.theme, missing.sources.theme], ["dark", "space"]);
  const invalid = resolve({ global: global({ scene: "C:\\evil" }) });
  assert.deepEqual(invalid.unresolvedRef, { ref: "C:\\evil", reason: "invalid", source: "global" });
  const unapproved = resolve({ projectUser: scoped({ scene: "global:neon" }) });
  assert.deepEqual(unapproved.unresolvedRef, { ref: "global:neon", reason: "approval_required", source: "project-user" });
  assert.deepEqual([unapproved.timelineOpacity, unapproved.promptOpacity], [90, 92], "an unresolved scene leaves the floors of the theme");
});

test("matching the scene's theme beats the global theme of the window and the overrides of scopes not above the scene's, each property on its own", () => {
  const matched = resolve({ global: global({ scene: "builtin:night-sky" }) });
  assert.deepEqual([matched.theme, matched.darker, matched.colorScheme], ["dark", true, "kale"]);
  assert.deepEqual([matched.sources.theme, matched.sources.darker, matched.sources.colorScheme], ["scene", "scene", "scene"]);
  assert.equal(differsFromBaseline(matched, baseline, true), true);
  assert.equal(releasesMatchOnManualChange(matched), true, "a manual theme change would be invisible: the match is released");
  // Matching off: the window's own theme, the scene stays.
  const unmatched = resolve({ global: global({ scene: "builtin:night-sky", matchSceneTheme: false }) });
  assert.deepEqual([unmatched.sceneRef, unmatched.theme, unmatched.darker, unmatched.colorScheme], ["builtin:night-sky", "light", false, "blueprint"]);
  assert.equal(releasesMatchOnManualChange(unmatched), false);
  // A scene chosen at the space; the space's own explicit theme is not strictly above it, so the recommendation holds.
  const sameScope = resolve({ space: scoped({ scene: "builtin:night-sky", theme: "light", colorScheme: "cherry" }) });
  assert.deepEqual([sameScope.theme, sameScope.colorScheme, sameScope.sources.theme], ["dark", "kale", "scene"]);
  // The project is above the space: its explicit theme wins over the space scene's recommendation; the other properties still match.
  const above = resolve({ space: scoped({ scene: "builtin:night-sky" }), projectUser: scoped({ theme: "light" }) });
  assert.deepEqual([above.theme, above.darker, above.colorScheme, above.sources.theme, above.sources.colorScheme], ["light", false, "kale", "project-user", "scene"]);
  // A match set explicitly by a project is the project's: a manual change of the window does not release it.
  const projectMatch = resolve({ space: scoped({ scene: "builtin:night-sky" }), projectUser: scoped({ matchSceneTheme: true }) });
  assert.deepEqual([projectMatch.sources.matchSceneTheme, releasesMatchOnManualChange(projectMatch)], ["project-user", false]);
  assert.equal(resolve({ space: scoped({ scene: "builtin:night-sky" }), projectUser: scoped({ matchSceneTheme: false }) }).theme, "light");
});

test("a property the scene does not recommend falls through to the explicit overrides, then the window; system follows the operating system", () => {
  const adaptive = resolve({ global: global({ scene: "builtin:liquid-mesh" }), space: scoped({ colorScheme: "plum" }) });
  assert.deepEqual([adaptive.theme, adaptive.darker, adaptive.colorScheme, adaptive.sources.theme, adaptive.sources.colorScheme], ["light", false, "plum", "baseline", "space"]);
  const system = resolve({ global: global({ scene: "builtin:liquid-mesh" }), space: scoped({ theme: "system", darker: true }) }, { systemDark: true });
  assert.deepEqual([system.theme, system.darker], ["dark", true]);
  assert.deepEqual([resolve({ space: scoped({ theme: "system" }) }, { systemDark: false }).theme], ["light"]);
  const baselineSystem = resolve({}, { baseline: { theme: "system", darker: true, colorScheme: "blueprint" }, systemDark: true });
  assert.deepEqual([baselineSystem.theme, baselineSystem.darker], ["dark", true]);
  // The light theme has no darker variant: a darker preference is dropped there.
  assert.equal(resolve({ global: global({ scene: "builtin:desert-dunes" }), space: scoped({ darker: true }) }).darker, false);
});

test("the picker shows its scene, its match choice and its sliders over everything, and is never written", () => {
  const layers: Partial<SceneLayers> = { global: global({ scene: "builtin:night-sky" }), projectUser: scoped({ theme: "light", timelineOpacity: 70 }) };
  const picked = resolve({ ...layers, pickerPreview: { scene: "builtin:desert-dunes", matchSceneTheme: true, timelineOpacity: 55, promptOpacity: 60, motion: "off" } });
  assert.deepEqual([picked.sceneRef, picked.sceneSource, picked.theme, picked.colorScheme], ["builtin:desert-dunes", "picker", "light", "orange"]);
  assert.deepEqual([picked.timelineOpacity, picked.promptOpacity, picked.sources.timelineOpacity, picked.motion, picked.animationsPaused], [55, 60, "picker", "off", true]);
  // The picker's match choice alone: the scene stays the saved one.
  const matchOff = resolve({ ...layers, pickerPreview: { scene: null, matchSceneTheme: false } });
  assert.deepEqual([matchOff.sceneRef, matchOff.theme, matchOff.sources.matchSceneTheme], ["builtin:night-sky", "light", "picker"]);
});

test("the opacities take an explicit override, else the scene's default, else the global sliders when custom, else the floor of the theme", () => {
  const night = { global: global({ scene: "builtin:night-sky" }) };
  assert.deepEqual([resolve(night).timelineOpacity, resolve(night).promptOpacity, resolve(night).sources.timelineOpacity, resolve(night).promptBlur], [82, 86, "scene", 6]);
  const custom = resolve({ global: global({ scene: "builtin:night-sky", customOpacity: true, timelineOpacity: 60, promptOpacity: 70 }) });
  assert.deepEqual([custom.timelineOpacity, custom.promptOpacity, custom.sources.timelineOpacity, custom.customOpacity], [60, 70, "global", true]);
  const explicit = resolve({ ...night, space: scoped({ timelineOpacity: 40 }), projectUser: scoped({ promptOpacity: 95 }) });
  assert.deepEqual([explicit.timelineOpacity, explicit.promptOpacity, explicit.sources.timelineOpacity, explicit.sources.promptOpacity], [40, 95, "space", "project-user"]);
  const mesh = resolve({ global: global({ scene: "builtin:liquid-mesh" }) });
  assert.deepEqual([mesh.timelineOpacity, mesh.promptOpacity, mesh.sources.timelineOpacity], [90, 92, "baseline"], "a scene without defaults leaves the floors");
  assert.deepEqual([resolve({ global: global({ scene: "builtin:liquid-mesh" }), space: scoped({ theme: "dark" }) }).timelineOpacity], [84], "the floor follows the effective theme");
  assert.deepEqual(themeOpacityFloor("dark"), { timeline: 84, prompt: 88 });
  assert.deepEqual([opacityBelowReadable("dark", 64), opacityBelowReadable("dark", 65), opacityBelowReadable("light", 81), opacityBelowReadable("light", 82)], [true, false, true, false]);
  assert.deepEqual(sceneSurfaceVariables(custom), { "--scene-timeline-opacity": "60%", "--scene-prompt-opacity": "70%", "--scene-prompt-blur": "6px" });
});

test("motion has three states: auto follows reduced motion, on always plays, off always pauses", () => {
  const animated = { global: global({ scene: "builtin:liquid-mesh" }) };
  assert.equal(resolve(animated, { reducedMotion: false }).animationsPaused, false);
  assert.equal(resolve(animated, { reducedMotion: true }).animationsPaused, true);
  assert.equal(resolve({ global: global({ scene: "builtin:liquid-mesh", motion: "on" }) }, { reducedMotion: true }).animationsPaused, false);
  assert.equal(resolve({ global: global({ scene: "builtin:liquid-mesh", motion: "off" }) }, { reducedMotion: false }).animationsPaused, true);
});

test("the shell appearance of a pane is the palette of its scheme in its theme; an unknown scheme falls back to Blueprint", () => {
  const kale = shownAppearanceOf({ theme: "dark", darker: true, colorScheme: "kale" }, null);
  assert.deepEqual([kale.theme, kale.scheme], ["dark", "kale"]);
  const unknown = shownAppearanceOf({ theme: "light", darker: false, colorScheme: "not-a-scheme" }, null);
  assert.equal(unknown.scheme, "blueprint");
  const custom = { id: "mine", name: "Mine", base: "blueprint", light: {}, dark: {}, darker: {} };
  assert.equal(shownAppearanceOf({ theme: "dark", darker: false, colorScheme: "custom:mine" }, [custom]).scheme, "custom:mine");
  assert.equal(shownAppearanceOf({ theme: "dark", darker: false, colorScheme: "custom:mine" }, []).scheme, "blueprint");
});

test("the DTOs of the host are read into bounded values, references are checked, and the layers carry their revisions", () => {
  const read = readScene({ ref: "space:work/glow", id: "glow", scope: "space", scopeOwner: "work", editable: true, inherited: false, trusted: true, customShaderSha256: null, contentStamp: "abc",
    name: "Glow", description: null, author: null, category: "weird", tags: ["a", "b"], fill: null, previewUrl: "app://codealta/_scenes/x",
    appearance: { preferredTheme: "purple", preferredDarker: null, preferredColorScheme: null, tone: "dark" }, surface: { timelineOpacity: 10, promptOpacity: 200, promptBlur: 99 },
    image: { url: null, fit: "stretch", position: "50% 30%", opacity: 3, blur: -1 },
    shader: { preset: "glow-mask", mode: "composite", shaderUrl: null, maskUrl: "app://codealta/_scenes/m", blendMode: "multiply", speed: 9, intensity: -1, opacity: 0, fps: 45, stillTime: 1, uniforms: [{ name: "u_glow", kind: "color", numbers: null, color: "#ff8800" }] } });
  assert.deepEqual([read.category, read.appearance.preferredTheme, read.surface.timelineOpacity, read.surface.promptOpacity, read.surface.promptBlur], ["custom", null, null, null, 8]);
  assert.deepEqual([read.image?.fit, read.image?.opacity, read.image?.blur, read.shader?.blendMode, read.shader?.speed, read.shader?.intensity, read.shader?.opacity, read.shader?.fps], ["cover", 1, 0, "normal", 4, 0, 0.05, 30]);
  assert.deepEqual([read.animated, read.shader?.uniforms.length, read.shader?.mode], [true, 1, "composite"]);
  assert.equal(readScene({ ...readSceneFixture(), shader: { ...readSceneFixture().shader!, preset: "unknown" } }).shader, null, "an unknown preset is no shader");
  assert.deepEqual(readScopedAppearance({ scene: null, matchSceneTheme: null, theme: "sepia", darker: null, colorScheme: null, timelineOpacity: 20, promptOpacity: null }), null);
  assert.deepEqual(readScopedAppearance({ scene: "none", matchSceneTheme: false, theme: "system", darker: true, colorScheme: "custom:x", timelineOpacity: 30, promptOpacity: 45 }),
    { scene: "none", matchSceneTheme: false, theme: "system", darker: true, colorScheme: "custom:x", timelineOpacity: 30, promptOpacity: 45 });
  assert.deepEqual(readGlobalScenePreferences({ scene: "", matchSceneTheme: true, motion: "sometimes", customOpacity: false, timelineOpacity: 1, promptOpacity: 88 }),
    { scene: "none", matchSceneTheme: true, motion: "auto", customOpacity: false, timelineOpacity: 84, promptOpacity: 88 });
  const layers = readSceneLayers({ status: "ok", scenesDisabled: false, global: null, space: null, projectUser: null, projectRepo: { scene: "builtin:x", matchSceneTheme: null, theme: null, darker: null, colorScheme: null, timelineOpacity: null, promptOpacity: null },
    projectRepoDigest: "deadbeef", projectRepoApproved: false, sessionPreview: "builtin:y", message: null, globalRevision: "g1", spaceRevision: null, projectUserRevision: "p1", projectRepoRevision: "dead" }, { scene: "none" });
  assert.deepEqual([layers.global, layers.projectRepo?.scene, layers.projectRepoApproved, layers.sessionPreview, layers.pickerPreview, layers.revisions],
    [defaultGlobalScenePreferences, "builtin:x", false, "builtin:y", { scene: "none" }, { global: "g1", space: null, projectUser: "p1", projectRepo: "dead" }]);
  for (const ref of ["builtin:night-sky", "global:my_scene.v2", "space:work/clean-grid", "project:p1/x", "project:x", "skill:cyberpunk-pack/neon-rain"]) assert.equal(isSceneRef(ref), true, ref);
  for (const ref of ["none", "night-sky", "builtin:Night", "space:work", "space:work/a/b", "builtin:..", "builtin:a.", "C:\\x", "global:"]) assert.equal(isSceneRef(ref), false, ref);
  assert.deepEqual([isSceneValue("none"), isSceneValue("builtin:x"), isSceneValue(""), sceneRefScope("skill:pack/x"), sceneRefScope("nope")], [true, true, false, "skill", null]);
});

function readSceneFixture() {
  return { ref: "builtin:x", id: "x", scope: "builtin", scopeOwner: null, editable: false, inherited: false, trusted: true, customShaderSha256: null, contentStamp: "1", name: "X", description: null,
    author: null, category: "shader", tags: [], fill: null, previewUrl: null, appearance: { preferredTheme: null, preferredDarker: null, preferredColorScheme: null, tone: "adaptive" },
    surface: { timelineOpacity: null, promptOpacity: null, promptBlur: 8 }, image: null,
    shader: { preset: "mesh", mode: "composite", shaderUrl: null, maskUrl: null, blendMode: "normal", speed: 1, intensity: 1, opacity: 1, fps: 30, stillTime: 2, uniforms: null } };
}
