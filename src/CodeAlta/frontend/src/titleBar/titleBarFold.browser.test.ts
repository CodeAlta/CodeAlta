import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import { build } from "esbuild";
import { browserBaseArgs, browserExecutable, endBrowser, waitForBrowserPort } from "../browserTarget";
import { devToolsAnswerLimit, pageWaitLimit, testLimit, testLimitRanOut } from "../testTime";

test("title bar fold handles touch, pinned-button hover, keyboard order, Escape, narrow plugin attention, and crowded tabs",
  { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const root = await mkdtemp(join(tmpdir(), "codealta-titlebar-fold-"));
  let browser: ReturnType<typeof spawn> | undefined;
  let socket: WebSocket | undefined;
  try {
    await build({ entryPoints: [fileURLToPath(new URL("./titleBarFold.mount.tsx", import.meta.url))], outfile: join(root, "fixture.js"), bundle: true, platform: "browser", format: "iife" });
    await writeFile(join(root, "style.css"),
      await readFile(new URL("../../node_modules/@blueprintjs/core/lib/css/blueprint.css", import.meta.url), "utf8")
      + await readFile(new URL("../../node_modules/flexlayout-react/style/dark.css", import.meta.url), "utf8")
      + await readFile(new URL("../style.css", import.meta.url), "utf8")
      + await readFile(new URL("../pluginButtons/pluginButtons.css", import.meta.url), "utf8")
      + await readFile(new URL("./titleBar.css", import.meta.url), "utf8"));
    const page = join(root, "fixture.html");
    await writeFile(page, '<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="style.css"></head><body class="bp6-dark"><div id="root"></div><script src="fixture.js"></script></body></html>');
    browser = spawn(browserExecutable!, [...browserBaseArgs, "--window-size=1200,500",
      `--user-data-dir=${join(root, "profile")}`, "--remote-debugging-port=0", "about:blank"], { stdio: ["ignore", "ignore", "pipe"], windowsHide: true });
    const port = await waitForBrowserPort(join(root, "profile"), browser);
    const pages: { type?: string; webSocketDebuggerUrl?: string }[] = await (await fetch(`http://127.0.0.1:${port}/json/list`, { signal: AbortSignal.timeout(testLimit(10_000)) })).json();
    socket = new WebSocket(pages.find(value => value.type === "page")!.webSocketDebuggerUrl!);
    await new Promise<void>((resolve, reject) => { socket!.addEventListener("open", () => resolve(), { once: true }); socket!.addEventListener("error", () => reject(Error("Browser unavailable")), { once: true }); });
    let sequence = 0;
    const command = (method: string, params: object = {}) => new Promise<any>((resolve, reject) => {
      const id = ++sequence;
      const timer = setTimeout(() => reject(Error(testLimitRanOut(devToolsAnswerLimit, `the answer to ${method}`))), devToolsAnswerLimit);
      const reply = (event: MessageEvent) => {
        const message = JSON.parse(String(event.data));
        if (message.id !== id) return;
        socket!.removeEventListener("message", reply); clearTimeout(timer);
        if (message.error) reject(Error(JSON.stringify(message.error))); else resolve(message.result);
      };
      socket!.addEventListener("message", reply); socket!.send(JSON.stringify({ id, method, params }));
    });
    const evaluate = async <T,>(expression: string): Promise<T> => {
      const result = await command("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
      assert.equal(result.exceptionDetails, undefined, JSON.stringify(result.exceptionDetails));
      return result.result?.value as T;
    };
    const wait = (expression: string, milliseconds = pageWaitLimit) => evaluate<boolean>(
      `new Promise(resolve=>{const end=Date.now()+${milliseconds};const tick=()=>{let ok=false;try{ok=!!(${expression})}catch{}ok?resolve(true):Date.now()>end?resolve(false):setTimeout(tick,25)};tick()})`);
    const foldState = () => evaluate<string | null>(`document.querySelector('.window-actions')?.getAttribute('data-fold') ?? null`);
    const rendered = `new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))`;

    await command("Page.navigate", { url: pathToFileURL(page).href });
    assert.equal(await wait(`window.titleBarFixture && document.querySelectorAll('.window-actions .plugin-button').length === 2`), true);

    // Fold immediately via Escape on a button in the title bar: window Escape must NOT run and focus moves to the handle.
    await evaluate(`document.querySelector('.window-actions .home-open').focus()`);
    await command("Input.dispatchKeyEvent", { type: "rawKeyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    assert.equal(await wait(`document.querySelector('.window-actions')?.getAttribute('data-fold') === 'folded'`), true);
    assert.equal(await evaluate(`document.activeElement?.classList.contains('window-actions-handle')`), true, "focus stays on handle after Escape");
    assert.equal(await evaluate(`window.titleBarFixture.getWindowEscapes()`), 0, "window Escape listener did not double-handle Escape");

    // Pressing Space/Enter on the focused handle opens peek, and Tab moves forward into the revealed actions.
    await command("Input.dispatchKeyEvent", { type: "rawKeyDown", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13 });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13 });
    assert.equal(await wait(`document.querySelector('.window-actions')?.getAttribute('data-fold') === 'peek'`), true);
    await command("Input.dispatchKeyEvent", { type: "rawKeyDown", key: "Tab", code: "Tab", windowsVirtualKeyCode: 9 });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Tab", code: "Tab", windowsVirtualKeyCode: 9 });
    const afterTab = await evaluate<string>(`document.activeElement?.getAttribute('aria-label') ?? ''`);
    assert.ok(afterTab.startsWith("Alerts"), `Tab from handle moves forward into first revealed action, got ${JSON.stringify(afterTab)}`);

    // Escape from a revealed button folds and refocuses handle without invoking window Escape.
    await command("Input.dispatchKeyEvent", { type: "rawKeyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    assert.equal(await wait(`document.querySelector('.window-actions')?.getAttribute('data-fold') === 'folded'`), true);
    assert.equal(await evaluate(`document.activeElement?.classList.contains('window-actions-handle')`), true);
    assert.equal(await evaluate(`window.titleBarFixture.getWindowEscapes()`), 0);
    await evaluate(`document.activeElement.blur()`);

    // Touch tap on the handle (pointerenter with pointerType='touch' + click) opens peek instead of opening and immediately closing.
    await evaluate(`(() => {
      const handle = document.querySelector('.window-actions-handle');
      handle.dispatchEvent(new PointerEvent('pointerenter', { bubbles: false, pointerType: 'touch' }));
      handle.dispatchEvent(new PointerEvent('pointerleave', { bubbles: false, pointerType: 'touch' }));
      handle.click();
    })()`);
    assert.equal(await foldState(), "peek", "single touch tap opens peek");
    await evaluate(`document.querySelector('.window-actions-handle').click()`);
    assert.equal(await foldState(), "folded", "second tap folds back");

    // Hovering a pinned zoomed button does NOT reveal the other buttons or shift the zoom button's coordinates.
    await evaluate(`window.titleBarFixture.setZoom(125)`);
    assert.equal(await wait(`document.querySelector('.window-zoom')?.getAttribute('data-zoomed') === 'true'`), true);
    const zoomRectBefore = await evaluate<{ left: number; top: number; width: number; height: number }>(
      `(() => { const r = document.querySelector('.window-zoom').getBoundingClientRect(); return { left: r.left, top: r.top, width: r.width, height: r.height }; })()`);
    assert.ok(zoomRectBefore.width > 0, "zoomed button is visible while folded");
    await command("Input.dispatchMouseEvent", { type: "mouseMoved", x: zoomRectBefore.left + zoomRectBefore.width / 2, y: zoomRectBefore.top + zoomRectBefore.height / 2 });
    await evaluate(rendered);
    assert.equal(await foldState(), "folded", "hovering pinned zoom button does not open peek");
    const zoomRectAfter = await evaluate<{ left: number }>(`({ left: document.querySelector('.window-zoom').getBoundingClientRect().left })`);
    assert.equal(Math.round(zoomRectAfter.left), Math.round(zoomRectBefore.left), "pinned zoom button did not move under cursor");

    // Hovering the handle with mouse reveals peek.
    const handleRect = await evaluate<{ left: number; top: number; width: number; height: number }>(
      `(() => { const r = document.querySelector('.window-actions-handle').getBoundingClientRect(); return { left: r.left, top: r.top, width: r.width, height: r.height }; })()`);
    await command("Input.dispatchMouseEvent", { type: "mouseMoved", x: handleRect.left + handleRect.width / 2, y: handleRect.top + handleRect.height / 2 });
    assert.equal(await wait(`document.querySelector('.window-actions')?.getAttribute('data-fold') === 'peek'`), true);

    // Move mouse away, open plugin context menu while peeking: data-menu-open holds the toolbar open and Escape closes the menu first.
    await command("Input.dispatchMouseEvent", { type: "mouseMoved", x: 10, y: 200 });
    await evaluate(`document.querySelector('.window-actions .plugin-button[data-button="stats"]').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 800, clientY: 20 }))`);
    assert.equal(await wait(`document.querySelector('.plugin-buttons')?.getAttribute('data-menu-open') === 'true' && !!document.querySelector('.session-tab-popup')`), true, "plugin context menu marks data-menu-open");
    await evaluate(`document.querySelector('.window-actions .home-open').focus()`);
    await command("Input.dispatchKeyEvent", { type: "rawKeyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    await evaluate(rendered);
    assert.equal(await foldState(), "peek", "Escape while plugin context menu is open does not fold the toolbar");
    assert.equal(await wait(`!document.querySelector('.plugin-buttons')?.hasAttribute('data-menu-open')`), true, "Escape closed the plugin context menu");
    await evaluate(`document.querySelector('.window-actions-handle').click()`);
    assert.equal(await foldState(), "folded");

    // Narrow window (<1100px): plugin buttons fold into More with aggregate attention badge, visible even when title bar is folded.
    await command("Emulation.setDeviceMetricsOverride", { width: 960, height: 500, deviceScaleFactor: 1, mobile: false });
    await evaluate(rendered);
    assert.equal(await wait(`!!document.querySelector('.plugin-buttons-more[data-attention="true"]')`), true, "More trigger carries aggregate attention");
    const moreWidth = await evaluate<number>(`document.querySelector('.plugin-buttons-more').getBoundingClientRect().width`);
    assert.ok(moreWidth > 0, "More trigger stays visible while title bar is folded because a folded plugin has attention");
    const moreLabel = await evaluate<string>(`document.querySelector('.plugin-buttons-more').getAttribute('aria-label')`);
    assert.equal(moreLabel, "More plugin buttons: 3");

    // Dock crowding: at a width where shown actions crowd the right pane (<200px remaining) but folded actions leave >=200px,
    // switching between always (shown) and auto (folded) recalculates crowding, and peeking does NOT flip crowding.
    await evaluate(`window.titleBarFixture.setZoom(100)`);
    await command("Emulation.setDeviceMetricsOverride", { width: 1050, height: 500, deviceScaleFactor: 1, mobile: false });
    await evaluate(rendered);
    // Find a viewport width where right pane is crowded when always shown, and uncrowded when folded.
    await evaluate(`window.titleBarFixture.setMode('always')`);
    await evaluate(rendered);
    let splitWidth = 0;
    for (const candidate of [1200, 1100, 1000, 960, 920, 880, 840]) {
      await command("Emulation.setDeviceMetricsOverride", { width: candidate, height: 500, deviceScaleFactor: 1, mobile: false });
      await evaluate(rendered);
      const isCrowded = await evaluate<boolean>(`!!document.querySelectorAll('.flexlayout__tabset_tabbar_outer')[1]?.hasAttribute('data-titlebar-crowded')`);
      if (isCrowded) { splitWidth = candidate; break; }
    }
    assert.ok(splitWidth > 0, "found width where shown actions crowd the right pane");
    // Now switch back to auto and fold via Escape without resizing the window: right pane must uncrowd immediately.
    await evaluate(`window.titleBarFixture.setMode('auto')`);
    await evaluate(`document.querySelector('.window-actions .home-open').focus()`);
    await command("Input.dispatchKeyEvent", { type: "rawKeyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    assert.equal(await wait(`document.querySelector('.window-actions')?.getAttribute('data-fold') === 'folded'`), true);
    await evaluate(rendered);
    const crowdedWhenFolded = await evaluate<boolean>(`!!document.querySelectorAll('.flexlayout__tabset_tabbar_outer')[1]?.hasAttribute('data-titlebar-crowded')`);
    assert.equal(crowdedWhenFolded, false, "folding uncrowds the right pane without requiring a window resize");

    // Peeking must NOT change crowding state.
    await evaluate(`document.querySelector('.window-actions-handle').click()`);
    assert.equal(await foldState(), "peek");
    await evaluate(rendered);
    const crowdedWhenPeek = await evaluate<boolean>(`!!document.querySelectorAll('.flexlayout__tabset_tabbar_outer')[1]?.hasAttribute('data-titlebar-crowded')`);
    assert.equal(crowdedWhenPeek, false, "peeking keeps the right pane uncrowded");
  } finally {
    socket?.close();
    await endBrowser(browser);
    await rm(root, { recursive: true, force: true, maxRetries: 8, retryDelay: 100 });
  }
});
