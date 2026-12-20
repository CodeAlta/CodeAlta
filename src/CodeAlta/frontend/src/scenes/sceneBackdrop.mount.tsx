// Disposable page: a draft and a conversation inside the scene layer, with the scenes a test switches between.
import { StrictMode, useState } from "react";
import { flushSync } from "react-dom";
import { createRoot } from "react-dom/client";
import { colorSchemeOf, defaultColorScheme, schemePalette, showAppearance } from "../colorSchemes";
import { ShellLanguageContext } from "../shellLanguage";
import { resolveEffectiveAppearance } from "./sceneResolution";
import { builtInShaderPresets, emptySceneLayers, type Scene } from "./sceneTypes";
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

function Conversation() {
  return <div className="session-workspace" data-active="true">
    <div className="session-timeline-area">
      <div className="timeline-scroll">
        <section className="conversation history">
          <div className="messages">
            <div className="timeline-message message-assistant" data-entry-type="answer"><div className="avatar" /><div className="message-body">The requested change is complete. <span className="muted-text" style={{ color: "var(--muted)" }}>12:00</span>
              <div className="markdown-content"><pre>export const example = true;</pre></div></div></div>
            <div className="timeline-tool-group" data-entry-type="tool"><div className="message"><div className="message-body">read_file</div></div></div>
          </div>
        </section>
      </div>
    </div>
    <div className="composer-region"><section className="owned-session prompt-surface"><div className="prompt-editor"><div className="monaco-editor"><div className="monaco-editor-background" /></div></div></section></div>
  </div>;
}

function Draft() {
  return <div className="session-workspace blank-project" data-active="true">
    <div className="session-timeline-area">
      <div className="timeline-scroll new-session-welcome"><div className="welcome-content"><p className="welcome-subtitle">Next session will start in Project.</p><p>Use the prompt below.</p></div></div>
    </div>
    <div className="composer-region"><section className="owned-session prompt-surface"><div className="prompt-editor"><div className="monaco-editor" /></div></section></div>
  </div>;
}

function Fixture() {
  const [sceneRef, setSceneRef] = useState<string | null>(null);
  const [draft, setDraft] = useState(false);
  const [dark, setDark] = useState(true);
  const [paused, setPaused] = useState(false);
  Object.assign(window, { sceneFixture: {
    set: (ref: string | null, options: { draft?: boolean; dark?: boolean; paused?: boolean } = {}) => flushSync(() => {
      setSceneRef(ref); setDraft(options.draft ?? false); setPaused(options.paused ?? false);
      const nextDark = options.dark ?? true; setDark(nextDark); theme(nextDark);
    }),
    pool: () => sceneContextPool().state(),
  } });
  // The theme of the fixture is the test's, not the scene's recommendation: matching is off.
  const effective = resolveEffectiveAppearance({ layers: { ...emptySceneLayers, global: { ...emptySceneLayers.global, scene: sceneRef ?? "none", motion: paused ? "off" : "on", matchSceneTheme: false } },
    baseline: { theme: dark ? "dark" : "light", darker: false, colorScheme: defaultColorScheme }, systemDark: dark, reducedMotion: false, scenesDisabled: false, lookup: ref => catalog.get(ref) ?? null });
  return <ShellLanguageContext.Provider value={{ locale: "en", choice: "en", setLanguage: noop }}>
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
