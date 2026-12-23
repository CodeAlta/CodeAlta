// Disposable page: a draft and a conversation inside the scene layer, with the scenes a test switches between.
import { StrictMode, useState } from "react";
import { flushSync } from "react-dom";
import { createRoot } from "react-dom/client";
import { Button, PopoverNext } from "@blueprintjs/core";
import { colorSchemeOf, defaultColorScheme, schemePalette, showAppearance } from "../colorSchemes";
import { MoreMenu } from "../promptSurface/MoreMenu";
import { entryEmphasisProperties, defaultTimelineEmphasis, emphasisProperties } from "../timelineEmphasis/timelineEmphasis";
import { createAppearancePreview } from "../appearancePreview";
import { ShellAppearance } from "../ShellAppearance";
import { ShellLanguageContext } from "../shellLanguage";
import { resolveEffectiveAppearance } from "./sceneResolution";
import { builtInShaderPresets, emptySceneLayers, type Scene } from "./sceneTypes";
import { createSceneRenderer, loadSceneTextures, sceneFragmentSource } from "./sceneShaderRuntime";
import { SessionSceneLayer } from "./SessionSceneLayer";
import { sceneContextPool } from "./webglContextPool";

const scene = (ref: string, changes: Partial<Scene>): Scene => ({
  ref, id: ref.slice(ref.indexOf(":") + 1), scope: "builtin", scopeOwner: null, editable: false, inherited: false, trusted: true, customShaderSha256: null, contentStamp: "1",
  name: ref, description: null, author: null, category: "scenic", tags: [], fill: null, previewUrl: null,
  appearance: { preferredTheme: null, preferredDarker: null, preferredColorScheme: null, tone: "adaptive" },
  surface: { timelineOpacity: null, promptOpacity: null, promptBlur: 8 }, image: null, shader: null, animated: false, ...changes });
const catalog = new Map<string, Scene>([
  ["builtin:plain", scene("builtin:plain", { fill: "linear-gradient(135deg, #0b1b3a, #3b1f5e)", appearance: { preferredTheme: "dark", preferredDarker: false, preferredColorScheme: null, tone: "dark" } })],
  ["builtin:mesh", scene("builtin:mesh", { fill: "#101418", animated: true, category: "shader",
    shader: { preset: "mesh", mode: "composite", shaderUrl: null, maskUrl: null, blendMode: "normal", speed: 1, intensity: 1, opacity: 1, fps: 30, stillTime: 2, uniforms: [] } })],
  // Every audited preset, as an overlay over a fill: the test compiles each where WebGL is there.
  ...builtInShaderPresets.map((preset): [string, Scene] => [`builtin:preset-${preset}`, scene(`builtin:preset-${preset}`, { fill: "#141a24", animated: true, category: "shader",
    shader: { preset, mode: "overlay", shaderUrl: null, maskUrl: null, blendMode: "normal", speed: 1, intensity: 1, opacity: 1, fps: 30, stillTime: 2, uniforms: [] } })]),
]);

const theme = (dark: boolean) => showAppearance(document.documentElement, "bp6-dark", { theme: dark ? "dark" : "light", scheme: defaultColorScheme,
  palette: schemePalette(colorSchemeOf(defaultColorScheme), dark ? "dark" : "light") });
const noop = () => {};

function Prompt() {
  return <div className="composer-region"><section className="owned-session prompt-surface">
    <div className="prompt-editor"><div className="monaco-editor"><div className="monaco-editor-background" /><input id="workspace-input" /></div></div>
    <div style={{ alignSelf: "flex-end" }}><MoreMenu>
      {["Session info", "Expand prompt editor", "Insert equation", "Insert model or agent prompt", "Snippets", "New artifact"].map(label =>
        <Button key={label} text={label} onClick={() => Object.assign(window, { sceneMenuPicked: label })} />)}
      <PopoverNext placement="left" content={<Button id="nested-action" text="Keep menu open" />} autoFocus={false} enforceFocus={false}>
        <Button id="nested-actions" data-keeps-menu text="Nested actions" />
      </PopoverNext>
    </MoreMenu></div>
  </section></div>;
}

function Conversation() {
  return <div className="session-workspace" data-active="true">
    <div className="session-timeline-area">
      <div className="timeline-scroll">
        <section className="conversation history">
          <div className="messages timeline-appearance-enabled" style={emphasisProperties({ ...defaultTimelineEmphasis, enabled: true })}>
            <div className="timeline-single-row" data-entry-type="answer" style={entryEmphasisProperties("answer")}><div className="message timeline-message message-assistant"><div className="avatar" /><div className="message-body"><div className="message-heading"><strong>Assistant</strong></div>The requested change is complete. <span className="muted-text" style={{ color: "var(--muted)" }}>12:00</span>
              <div className="markdown-content"><pre>export const example = true;</pre></div></div></div></div>
            <div className="timeline-tool-group" data-entry-type="tool" style={entryEmphasisProperties("tool")}><div className="timeline-tool-group-heading">Tool calls</div><div className="message timeline-message"><div className="message-body">read_file</div></div></div>
          </div>
        </section>
      </div>
    </div>
    <Prompt />
  </div>;
}

function Draft() {
  return <div className="session-workspace blank-project" data-active="true">
    <div className="session-timeline-area">
      <div className="timeline-scroll new-session-welcome"><div className="welcome-content"><p className="welcome-subtitle">Next session will start in Project.</p><p>Use the prompt below.</p></div></div>
    </div>
    <Prompt />
  </div>;
}

const previewStore = createAppearancePreview();
const committed = { theme: "dark" as const, scheme: defaultColorScheme, palette: schemePalette(colorSchemeOf(defaultColorScheme), "dark") };
// Exercise both decode paths with the same asymmetric image. WebGL reads the bottom row first.
async function textureProbe(side: number) {
  const input = document.createElement("canvas"); input.width = input.height = side;
  const ctx = input.getContext("2d")!;
  ctx.fillStyle = "red"; ctx.fillRect(0, 0, side, side / 2);
  ctx.fillStyle = "blue"; ctx.fillRect(0, side / 2, side, side / 2);
  const url = URL.createObjectURL(await new Promise<Blob>(resolve => input.toBlob(blob => resolve(blob!))));
  try {
    const [image, mask] = await loadSceneTextures(url, url, new AbortController().signal);
    if (!image || !mask) throw Error("textures did not decode");
    const canvas = document.createElement("canvas"); canvas.width = canvas.height = 2;
    const gl = canvas.getContext("webgl")!;
    const renderer = createSceneRenderer(gl, { image, mask, imageFit: "fill", imagePosition: "50% 50%", shader: catalog.get("builtin:mesh")!.shader!,
      fragmentSource: sceneFragmentSource("void main(){ gl_FragColor = 0.5 * (texture2D(u_image,v_uv) + texture2D(u_mask,v_uv)); }") });
    if (!("draw" in renderer)) throw Error(renderer.error);
    renderer.draw(0, { bg: [0,0,0], panel: [0,0,0], accent: [1,1,1], text: [1,1,1], isDark: true }, 1);
    const pixels = new Uint8Array(16); gl.readPixels(0,0,2,2,gl.RGBA,gl.UNSIGNED_BYTE,pixels);
    renderer.dispose(); gl.getExtension("WEBGL_lose_context")?.loseContext();
    return { top: [...pixels.slice(8,12)], bottom: [...pixels.slice(0,4)], closed: [image.source.width, mask.source.width],
      bytes: 4 * (image.width * image.height + mask.width * mask.height) };
  } finally { URL.revokeObjectURL(url); }
}

function Fixture() {
  const [nativeTest, setNativeTest] = useState(false);
  const [sceneRef, setSceneRef] = useState<string | null>(null);
  const [draft, setDraft] = useState(false);
  const [dark, setDark] = useState(true);
  const [paused, setPaused] = useState(false);
  Object.assign(window, { sceneFixture: {
    set: (ref: string | null, options: { draft?: boolean; dark?: boolean; paused?: boolean } = {}) => flushSync(() => {
      setSceneRef(ref); setDraft(options.draft ?? false); setPaused(options.paused ?? false);
      const nextDark = options.dark ?? true; setDark(nextDark); theme(nextDark);
    }),
    textureProbe,
    native: () => flushSync(() => setNativeTest(true)),
    preview: (on: boolean) => previewStore.set(on ? { scheme: { id: "test", base: "blueprint", name: "test", darker: {}, light: {}, dark: {} }, variant: "light" } : null),
    pool: () => sceneContextPool().state(),
  } });
  // The theme of the fixture is the test's, not the scene's recommendation: matching is off.
  const effective = resolveEffectiveAppearance({ layers: { ...emptySceneLayers, global: { ...emptySceneLayers.global, scene: sceneRef ?? "none", motion: paused ? "off" : "on", matchSceneTheme: false } },
    baseline: { theme: dark ? "dark" : "light", darker: false, colorScheme: defaultColorScheme }, systemDark: dark, reducedMotion: false, scenesDisabled: false, lookup: ref => catalog.get(ref) ?? null });
  return <ShellLanguageContext.Provider value={{ locale: "en", choice: "en", setLanguage: noop }}>
    {nativeTest && <ShellAppearance appearance={committed} preview={previewStore} />}
    <div className="ide-shell" style={{ position: "absolute", inset: 0, display: "flex" }}>
      <div className="session-tab-content" style={{ flex: 1, position: "relative" }}>
        <SessionSceneLayer effective={effective} visible observing focused paletteKey={dark ? "dark" : "light"}>
          {draft ? <Draft /> : <Conversation />}
        </SessionSceneLayer>
      </div>
    </div>
  </ShellLanguageContext.Provider>;
}

theme(true);
createRoot(document.getElementById("root")!).render(<StrictMode><Fixture /></StrictMode>);
