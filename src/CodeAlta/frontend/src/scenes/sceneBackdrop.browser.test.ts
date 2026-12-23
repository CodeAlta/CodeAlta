import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import { build } from "esbuild";
import { browserBaseArgs, browserExecutable, waitForBrowserPort } from "../browserTarget";
import { blueprintPaletteVariables } from "../blueprintPalette";
import { devToolsAnswerLimit, pageWaitLimit, testLimit, testLimitRanOut } from "../testTime";
import { builtInShaderPresets } from "./sceneTypes";

// The alpha of a computed color: `color(srgb r g b / a)` (what color-mix computes to), `rgba(r, g, b, a)`, `transparent`, or an opaque color.
const alphaOf = `(color => { const slash = /\\/\\s*([0-9.]+)(%?)\\s*\\)$/.exec(color); if (slash) return slash[2] ? Number(slash[1]) / 100 : Number(slash[1]);
  const legacy = /^rgba?\\(([^)]+)\\)$/.exec(color); if (legacy) { const parts = legacy[1].split(/[\\s,]+/).filter(Boolean); return parts.length === 4 ? Number(parts[3]) : 1; }
  return color === "transparent" ? 0 : 1; })`;

test("a pane without a scene is the pane alone; with one, the surfaces over the picture are translucent once, and opaque again under high contrast", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const root = await mkdtemp(join(tmpdir(), "codealta-scene-backdrop-"));
  let browser: ReturnType<typeof spawn> | undefined;
  let socket: WebSocket | undefined;
  try {
    await build({ entryPoints: [fileURLToPath(new URL("./sceneBackdrop.mount.tsx", import.meta.url))], outfile: join(root, "fixture.js"),
      bundle: true, platform: "browser", format: "iife", define: { "process.env.NODE_ENV": '"development"' },
      plugins: [{ name: "no-host", setup(bundle) {
        bundle.onResolve({ filter: /^#neoastra$/ }, () => ({ path: "neoastra", namespace: "no-host" }));
        bundle.onLoad({ filter: /.*/, namespace: "no-host" }, () => ({ contents: "export const boot = { appearance: async request => { (window.nativeCalls ??= []).push(request); } };", loader: "js" }));
      } }] });
    await writeFile(join(root, "style.css"), blueprintPaletteVariables(await readFile(new URL("../../node_modules/@blueprintjs/core/lib/css/blueprint.css", import.meta.url), "utf8"))
      + await readFile(new URL("../style.css", import.meta.url), "utf8") + await readFile(new URL("../timelineEmphasis/timelineEmphasis.css", import.meta.url), "utf8") + await readFile(new URL("./scenes.css", import.meta.url), "utf8"));
    const page = join(root, "fixture.html");
    await writeFile(page, '<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="style.css"></head><body><div id="root"></div><script src="fixture.js"></script></body></html>');
    browser = spawn(browserExecutable!, [...browserBaseArgs, `--user-data-dir=${join(root, "profile")}`, "--remote-debugging-port=0", "about:blank"],
      { stdio: ["ignore", "ignore", "pipe"], windowsHide: true });
    const port = await waitForBrowserPort(join(root, "profile"), browser);
    const pages: { type?: string; webSocketDebuggerUrl?: string }[] = await (await fetch(`http://127.0.0.1:${port}/json/list`, { signal: AbortSignal.timeout(testLimit(10_000)) })).json();
    socket = new WebSocket(pages.find(value => value.type === "page")!.webSocketDebuggerUrl!);
    await new Promise<void>((resolve, reject) => { socket!.addEventListener("open", () => resolve(), { once: true }); socket!.addEventListener("error", () => reject(Error("browser unavailable")), { once: true }); });
    let sequence = 0;
    const problems: string[] = [];
    socket.addEventListener("message", event => {
      const message = JSON.parse(String(event.data));
      if (message.method === "Runtime.exceptionThrown") problems.push(JSON.stringify(message.params.exceptionDetails));
      if (message.method === "Runtime.consoleAPICalled" && message.params.type === "error") problems.push(JSON.stringify(message.params.args));
    });
    const command = (method: string, params: object = {}) => new Promise<{ result?: { value?: unknown }; exceptionDetails?: unknown }>((resolve, reject) => {
      const id = ++sequence;
      const reply = (event: MessageEvent) => {
        const message = JSON.parse(String(event.data)); if (message.id !== id) return;
        socket!.removeEventListener("message", reply); clearTimeout(timer);
        if (message.error) reject(Error(`${method}: ${JSON.stringify(message.error)}`)); else resolve(message.result ?? {});
      };
      const timer = setTimeout(() => { socket!.removeEventListener("message", reply); reject(Error(testLimitRanOut(devToolsAnswerLimit, `the answer to ${method}`))); }, devToolsAnswerLimit);
      socket!.addEventListener("message", reply); socket!.send(JSON.stringify({ id, method, params }));
    });
    const evaluate = async <T,>(expression: string): Promise<T> => {
      const result = await command("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
      assert.equal(result.exceptionDetails, undefined, JSON.stringify(result.exceptionDetails));
      return result.result?.value as T;
    };
    const wait = (condition: string) => evaluate<boolean>(`new Promise(resolve => { const end = Date.now() + ${pageWaitLimit}; (function check() {
      if (${condition}) resolve(true); else if (Date.now() > end) resolve(false); else requestAnimationFrame(check); })(); })`);
    const frames = () => evaluate("new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))");
    const alpha = (selector: string, property = "backgroundColor", pseudo: string | null = null) => evaluate<number>(`${alphaOf}(getComputedStyle(document.querySelector(${JSON.stringify(selector)}), ${JSON.stringify(pseudo)}).${property})`);
    const style = (selector: string, property: string) => evaluate<string>(`getComputedStyle(document.querySelector(${JSON.stringify(selector)})).${property}`);
    await command("Runtime.enable");
    await command("Page.enable");
    await command("Emulation.setDeviceMetricsOverride", { width: 1200, height: 800, deviceScaleFactor: 1, mobile: false });
    const reduced = { name: "prefers-reduced-motion", value: "reduce" };
    await command("Emulation.setEmulatedMedia", { features: [reduced] });
    await command("Page.navigate", { url: pathToFileURL(page).href });
    assert.equal(await wait("window.sceneFixture && !!document.querySelector('.timeline-message')"), true, problems.join("\n"));

    // No scene: the pane is the first child of the tab, and nothing of the scenes is in the document or in its styles.
    assert.equal(await evaluate("document.querySelector('.session-tab-content').firstElementChild.className"), "session-workspace");
    assert.deepEqual(await evaluate("[document.querySelectorAll('[data-has-scene], .scene-backdrop, canvas').length, document.querySelectorAll('[style*=\"--scene\"]').length]"), [0, 0]);
    assert.equal(await style(".owned-session.prompt-surface", "backdropFilter"), "none");
    assert.equal(await alpha(".timeline-message"), 1, "the cards are opaque without a scene");
    assert.equal(await style(".session-tab-content", "isolation"), "auto");
    const plainCardColor = await style(".timeline-message", "backgroundColor");
    assert.deepEqual(await evaluate("sceneFixture.pool()"), { granted: [], waiting: [], looping: false, degraded: false }, "no context, no frame loop");

    await evaluate("window.inputBefore = document.querySelector('#workspace-input'); inputBefore.value = 'unsent'; inputBefore.focus();");
    for (const ref of ["builtin:plain", "builtin:preset-mesh", null]) {
      await evaluate(`sceneFixture.set(${JSON.stringify(ref)})`); await frames();
      assert.equal(await evaluate("document.activeElement === inputBefore && document.querySelector('#workspace-input') === inputBefore && inputBefore.value === 'unsent'"), true, "scene changes preserve the focused input");
    }

    // A static scene: one host, one backdrop, no canvas; the cards and the prompt are translucent once each, the editor internals transparent.
    await evaluate("sceneFixture.set('builtin:plain')");
    await frames();
    assert.equal(await evaluate("document.querySelectorAll('.session-tab-content[data-has-scene=\"true\"]').length"), 1, "StrictMode mounts one host");
    assert.deepEqual(await evaluate("[document.querySelectorAll('.scene-backdrop').length, document.querySelectorAll('canvas').length, document.querySelector('.scene-backdrop').dataset.shader]"), [1, 0, "none"]);
    assert.equal(await evaluate("document.querySelector('[data-has-scene]').style.getPropertyValue('--scene-timeline-opacity')"), "84%", "the dark default");
    const cardAlpha = await alpha(".timeline-message");
    assert.ok(cardAlpha > 0.8 && cardAlpha < 0.9, `the card surface is translucent once: ${cardAlpha} (${await style(".timeline-message", "backgroundColor")})`);
    assert.notEqual(await style(".timeline-message", "backgroundColor"), plainCardColor);
    const promptAlpha = await alpha(".owned-session.prompt-surface", "backgroundColor", "::before");
    assert.ok(Math.abs(promptAlpha - 0.88) < 0.01, `the prompt surface is at 88%: ${promptAlpha}`);
    assert.equal(await style(".owned-session.prompt-surface", "backdropFilter"), "none");
    assert.equal(await evaluate("getComputedStyle(document.querySelector('.prompt-surface'), '::before').backdropFilter"), "blur(8px)");
    assert.equal(await alpha(".monaco-editor-background"), 0, "the editor internals do not stack a fill over the prompt");
    const editorAlpha = await alpha(".prompt-editor");
    assert.ok(Math.abs(editorAlpha - 0.28) < 0.01, `the editor alone has its inner shade: ${editorAlpha}`);
    assert.ok(await alpha(".markdown-content pre") >= 0.94, "code stays firm");
    assert.equal(await style(".timeline-scroll", "backgroundColor"), "rgba(0, 0, 0, 0)", "the timeline shows the scene between the cards");
    assert.equal(await style(".scene-backdrop", "pointerEvents"), "none");
    assert.equal(await style(".scene-backdrop", "contain"), "strict");
    assert.equal(await evaluate("document.querySelector('.scene-backdrop').dataset.veil ?? null"), null, "dark artwork under the dark theme needs no wash");
    // The pane keeps its place and its size inside the host.
    assert.deepEqual(await evaluate("(() => { const tab = document.querySelector('.session-tab-content').getBoundingClientRect(), pane = document.querySelector('.session-workspace').getBoundingClientRect(); return [Math.round(pane.width - tab.width), Math.round(pane.height - tab.height)]; })()"), [0, 0]);

    // #703: WebKit clips fixed descendants of an overflow-hidden stacking context. The prompt must not create one,
    // even while its menu is open. Check the actual layout and hit targets too: a bounding box alone misses clipping.
    const click = async (selector: string) => {
      const point = await evaluate<{ x: number; y: number; hit: boolean }>(`(() => {
        const element = document.querySelector(${JSON.stringify(selector)}), rect = element.getBoundingClientRect();
        const x = rect.left + rect.width / 2, y = rect.top + rect.height / 2;
        return { x, y, hit: element.contains(document.elementFromPoint(x, y)) };
      })()`);
      assert.ok(point.hit, `${selector} is exposed to the pointer`);
      const { x, y } = point;
      await command("Input.dispatchMouseEvent", { type: "mousePressed", x, y, button: "left", buttons: 1, clickCount: 1 });
      await command("Input.dispatchMouseEvent", { type: "mouseReleased", x, y, button: "left", buttons: 0, clickCount: 1 });
    };
    const openMenu = async () => {
      await click(".prompt-surface-more > summary");
      assert.equal(await wait("document.querySelector('.prompt-surface-more[open]') && document.querySelector('.prompt-surface-more-menu').style.bottom !== ''"), true);
      await frames();
    };
    for (const width of [1200, 480]) for (const dark of [true, false]) for (const draft of [true, false]) for (const ref of [null, "builtin:plain"]) {
      const context = JSON.stringify({ width, dark, draft, ref });
      await command("Emulation.setDeviceMetricsOverride", { width, height: 800, deviceScaleFactor: 1, mobile: false });
      await evaluate(`sceneFixture.set(${JSON.stringify(ref)}, { dark: ${dark}, draft: ${draft} }); window.sceneMenuPicked = null`);
      await frames();
      await openMenu();
      assert.equal(await style(".prompt-surface", "isolation"), "auto", `${context}: no prompt-only stacking context`);
      assert.equal(await style(".prompt-surface", "zIndex"), "auto", `${context}: opening the menu does not create a clipping layer`);
      const placement = await evaluate<{ right: number; bottom: number; inside: boolean; abovePrompt: boolean; exposed: boolean[] }>(`(() => {
        const menu = document.querySelector('.prompt-surface-more-menu'), rect = menu.getBoundingClientRect();
        const button = document.querySelector('.prompt-surface-more > summary').getBoundingClientRect();
        const items = [...menu.querySelectorAll('button')];
        return { right: rect.right - Math.min(innerWidth - 8, button.right), bottom: rect.bottom - button.top + 6,
          inside: rect.left >= 0 && rect.top >= 0 && rect.right <= innerWidth && rect.bottom <= innerHeight,
          abovePrompt: items[0].getBoundingClientRect().bottom < document.querySelector('.prompt-surface').getBoundingClientRect().top,
          exposed: items.map(item => { const r = item.getBoundingClientRect();
            return r.width > 0 && r.height > 0 && [r.top + 2, (r.top + r.bottom) / 2, r.bottom - 2]
              .every(y => item.contains(document.elementFromPoint((r.left + r.right) / 2, y)));
          }) };
      })()`);
      assert.ok(Math.abs(placement.right) < 1 && Math.abs(placement.bottom) < 1 && placement.inside && placement.abovePrompt
        && placement.exposed.length === 7 && placement.exposed.every(Boolean), `${context}: ${JSON.stringify(placement)}`);
      await click(".prompt-surface-more-menu button");
      assert.equal(await evaluate("window.sceneMenuPicked"), "Session info", `${context}: the item above the prompt receives the click`);
      assert.equal(await wait("!document.querySelector('.prompt-surface-more[open]')"), true);
    }

    // A control's portalled popover stays above the menu, receives clicks, and does not dismiss the menu.
    await command("Emulation.setDeviceMetricsOverride", { width: 1200, height: 800, deviceScaleFactor: 1, mobile: false });
    await evaluate("sceneFixture.set('builtin:plain')");
    await frames();
    await openMenu();
    await click("#nested-actions");
    assert.equal(await wait("!!document.querySelector('.bp6-portal #nested-action')"), true);
    await evaluate("Promise.all(document.getAnimations().map(animation => animation.finished.catch(() => {})))");
    await frames();
    await click("#nested-action");
    assert.equal(await evaluate("document.querySelector('.prompt-surface-more').open"), true);
    // Outside-click and Escape still close the menu; Escape gives focus back to its summary.
    await click("#workspace-input");
    assert.equal(await wait("!document.querySelector('.prompt-surface-more[open]') && !document.querySelector('#nested-action')"), true);
    await openMenu();
    await evaluate("document.querySelector('.prompt-surface-more-menu button').focus()");
    await command("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    assert.equal(await wait("!document.querySelector('.prompt-surface-more[open]')"), true);
    assert.equal(await evaluate("document.activeElement === document.querySelector('.prompt-surface-more > summary')"), true);

    // Measure the colors Chromium actually paints, including emphasis opacity, over black and white.
    const checkHeadings = async () => {
      await evaluate("Promise.all(document.getAnimations().map(animation => animation.finished.catch(() => {})))");
      for (const [heading, surface] of [[".timeline-tool-group-heading", ".timeline-tool-group"], [".message-heading strong", ".message-assistant"]]) {
        const ratios = await evaluate<number[]>(`(() => {
          const ctx = document.createElement('canvas').getContext('2d'), h = document.querySelector(${JSON.stringify(heading)}), bg = document.querySelector(${JSON.stringify(surface)});
          let opacity = 1; for (let node = h; node !== bg; node = node.parentElement) opacity *= Number(getComputedStyle(node).opacity);
          const luminance = () => [...ctx.getImageData(0,0,1,1).data].slice(0,3).reduce((sum,c,i) => {const v=c/255; return sum + [0.2126,0.7152,0.0722][i]*(v <= .04045 ? v/12.92 : ((v+.055)/1.055)**2.4);},0);
          return ['white','black'].map(pixel => {
            ctx.globalAlpha=1; ctx.fillStyle=pixel;ctx.fillRect(0,0,1,1);ctx.fillStyle=getComputedStyle(bg).backgroundColor;ctx.fillRect(0,0,1,1);
            const base=luminance();ctx.fillStyle=getComputedStyle(h).color;ctx.globalAlpha=opacity;ctx.fillRect(0,0,1,1);const text=luminance();
            return (Math.max(base,text)+.05)/(Math.min(base,text)+.05);
          });
        })()`);
        assert.ok(ratios.every(value => value >= 4.5), heading + ": " + ratios);
      }
    };
    await checkHeadings();
    assert.equal(await alpha(".timeline-tool-group > .message"), 0);

    // The light theme: its own floors, and a wash over the dark artwork.
    await evaluate("sceneFixture.set('builtin:plain', { dark: false })");
    await frames();
    assert.equal(await evaluate("document.querySelector('[data-has-scene]').style.getPropertyValue('--scene-timeline-opacity')"), "90%");
    assert.equal(await evaluate("document.querySelector('.scene-backdrop').dataset.veil"), "on");
    await checkHeadings();
    const lightPrompt = await alpha(".owned-session.prompt-surface", "backgroundColor", "::before");
    assert.ok(Math.abs(lightPrompt - 0.92) < 0.01, `the light prompt surface is at 92%: ${lightPrompt}`);

    // The draft: its welcome is a pill the size of its text, not the full height of the pane.
    await evaluate("sceneFixture.set('builtin:plain', { draft: true })");
    await frames();
    assert.equal(await style(".welcome-content", "minHeight"), "auto");
    assert.deepEqual(await evaluate("(() => { const welcome = document.querySelector('.new-session-welcome').getBoundingClientRect(), pill = document.querySelector('.welcome-content').getBoundingClientRect(); return [pill.height < welcome.height - 40, pill.width < welcome.width - 40]; })()"), [true, true]);
    assert.equal(await style(".welcome-content", "backdropFilter"), "blur(8px)");

    // More contrast asked of the system: the picture goes and every surface is opaque, whatever the host's variables say.
    await evaluate("sceneFixture.set('builtin:plain')");
    await command("Emulation.setEmulatedMedia", { features: [reduced, { name: "prefers-contrast", value: "more" }] });
    await frames();
    assert.equal(await style(".scene-backdrop", "display"), "none");
    await evaluate("Promise.all(document.getAnimations().map(animation => animation.finished.catch(() => {})))");
    assert.equal(await alpha(".timeline-tool-group"), 1);
    assert.equal(await alpha(".timeline-message"), 1, "the cards are opaque under high contrast");
    assert.equal(await alpha(".owned-session.prompt-surface", "backgroundColor", "::before"), 1);
    assert.ok(["none", "blur(0px)"].includes(await style(".owned-session.prompt-surface", "backdropFilter")), "no blur under high contrast");
    await command("Emulation.setEmulatedMedia", { features: [reduced, { name: "prefers-contrast", value: "no-preference" }] });
    await frames();
    assert.ok(await alpha(".timeline-message") < 0.9, "translucent again once contrast is usual");

    // An animated scene asks the pool for one context, draws on one canvas, and shows its picture where WebGL is not there.
    await evaluate("sceneFixture.set('builtin:mesh')");
    assert.equal(await wait("document.querySelector('.scene-backdrop') && document.querySelector('.scene-backdrop').dataset.shader !== 'loading' && document.querySelector('.scene-backdrop').dataset.shader !== 'none'"), true);
    const shaderState = await evaluate<string>("document.querySelector('.scene-backdrop').dataset.shader");
    assert.ok(["running", "static"].includes(shaderState), `the shader runs, or the picture stays without WebGL: ${shaderState}`);
    assert.equal(await evaluate("document.querySelectorAll('.scene-backdrop-canvas').length"), 1);
    const pool = await evaluate<{ granted: string[]; looping: boolean }>("sceneFixture.pool()");
    assert.ok(pool.granted.length <= 1, `at most one context for one pane: ${JSON.stringify(pool)}`);
    const webgl = await evaluate<boolean>("!!document.createElement('canvas').getContext('webgl')");
    if (webgl) assert.equal(shaderState, "running", `with WebGL the shader runs: ${await evaluate("document.querySelector('.scene-backdrop').title")}`);
    if (shaderState === "running") {
      assert.deepEqual([pool.granted.length, pool.looping], [1, true]);
      assert.ok(await evaluate<number>("document.querySelector('.scene-backdrop-canvas').width") <= 1280);
      for (const side of [2, 2048]) {
        const texture = await evaluate<{top: number[]; bottom: number[]; closed: number[]; bytes: number}>(`sceneFixture.textureProbe(${side})`);
        assert.deepEqual([texture.top, texture.bottom, texture.closed], [[255,0,0,255],[0,0,255,255],[0,0]], "upright uploads release both decoded bitmaps");
        assert.ok(texture.bytes > 0 && texture.bytes <= 16 * 1024 * 1024);
      }
      // Every audited preset compiles and draws.
      for (const preset of builtInShaderPresets) {
        await evaluate(`sceneFixture.set('builtin:preset-${preset}')`);
        assert.equal(await wait("['running', 'failed'].includes(document.querySelector('.scene-backdrop')?.dataset.shader)"), true,
          `${preset}: ${await evaluate("JSON.stringify([document.querySelector('.scene-backdrop')?.dataset.shader, document.querySelector('.scene-backdrop')?.title, sceneFixture.pool(), document.querySelector('canvas')?.getContext('webgl')?.isContextLost()])")}`);
        assert.equal(await evaluate("document.querySelector('.scene-backdrop').dataset.shader"), "running", `${preset}: ${await evaluate("document.querySelector('.scene-backdrop').title")}`);
      }
      // Paused: the frame loop stops and the context is given back after a moment; the picture stays.
      await evaluate("sceneFixture.set('builtin:mesh', { paused: true })");
      assert.equal(await wait("sceneFixture.pool().granted.length === 0 && !sceneFixture.pool().looping"), true);
      assert.equal(await evaluate("document.querySelector('.scene-backdrop').dataset.shader"), "static");
    }
    // Back to no scene: everything of the scenes leaves the document, and the pool holds nothing.
    await evaluate("sceneFixture.set(null)");
    await frames();
    assert.deepEqual(await evaluate("[document.querySelectorAll('[data-has-scene], .scene-backdrop, canvas').length, sceneFixture.pool().granted.length, sceneFixture.pool().looping]"), [0, 0, false]);
    await evaluate("sceneFixture.native(); sceneFixture.preview(true)");
    assert.equal(await wait("window.nativeCalls?.at(-1)?.theme === 'light'"), true);
    await evaluate("sceneFixture.preview(false)");
    assert.equal(await wait("window.nativeCalls.at(-1)?.theme === 'dark'"), true);
    assert.equal(await evaluate("window.nativeCalls.filter(c => c.persist).every(c => c.theme === 'dark') && JSON.parse(localStorage.getItem('codealta.desktop.splash.v1')).theme === 'dark'"), true);
    assert.deepEqual(problems, [], "no browser errors");
  } finally {
    if (socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify({ id: 9999, method: "Browser.close" }));
    socket?.close(); browser?.kill(); await rm(root, { recursive: true, force: true, maxRetries: 8, retryDelay: 100 });
  }
});
