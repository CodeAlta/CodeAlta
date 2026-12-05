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

const edge = browserExecutable;

test("a canvas is a document unless its view asks for the tab, which its content then fills in any pane, without scrolling the tab", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  const root = await mkdtemp(join(tmpdir(), "codealta-canvas-layout-"));
  let browser: ReturnType<typeof spawn> | undefined;
  let socket: WebSocket | undefined;
  try {
    await build({ entryPoints: [fileURLToPath(new URL("./canvasRpc.mount.tsx", import.meta.url))], outfile: join(root, "fixture.js"), bundle: true, platform: "browser", format: "iife" });
    await writeFile(join(root, "style.css"), await readFile(new URL("../style.css", import.meta.url), "utf8") + await readFile(new URL("./canvases.css", import.meta.url), "utf8"));
    // The tab is in a pane that is wider than a document and does not reach the bottom of the window, as in a split.
    const page = join(root, "fixture.html");
    await writeFile(page, '<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="style.css"></head><body style="margin:0">'
      + '<div id="pane" style="width:1500px;height:420px"><div id="root" style="height:100%"></div></div><script src="fixture.js"></script></body></html>');
    browser = spawn(edge!, [...browserBaseArgs, `--user-data-dir=${join(root, "profile")}`, "--remote-debugging-port=0", "about:blank"], { stdio: ["ignore", "ignore", "pipe"], windowsHide: true });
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
    const wait = async (expression: string, label = expression) => assert.equal(await evaluate<boolean>(
      `new Promise(resolve=>{const end=Date.now()+${pageWaitLimit};const tick=()=>{let ok=false;try{ok=!!(${expression})}catch{}ok?resolve(true):Date.now()>end?resolve(false):setTimeout(tick,25)};tick()})`), true, label);
    const panel = "document.querySelector('.canvas-panel')", content = "document.querySelector('.canvas-panel > .canvas-html')", board = "document.querySelector('.rpc-board')";
    // The box of an element, to the pixel: left, top, width, height.
    const box = (element: string) => `(() => { const r = ${element}.getBoundingClientRect(); return [r.left, r.top, r.width, r.height].map(Math.round); })()`;
    const drawn = `${board}?.querySelector('.call')?.textContent === 'echo 1'`;
    const open = async (layout: string | null) => {
      await command("Page.navigate", { url: pathToFileURL(page).href });
      await wait("window.rpcFixture", "the fixture is there");
      await evaluate(`rpcFixture.layout = ${JSON.stringify(layout)}; rpcFixture.render()`);
      await wait(drawn, "the script of the canvas drew");
    };
    await command("Page.enable");
    await command("Emulation.setDeviceMetricsOverride", { width: 1700, height: 900, deviceScaleFactor: 1, mobile: false });

    // A document, as every canvas was: a column of a readable width with margins, in a tab that scrolls.
    await open(null);
    assert.deepEqual(await evaluate(`[${panel}.dataset.layout ?? null, getComputedStyle(${panel}).overflowY, getComputedStyle(${content}).maxWidth, getComputedStyle(${content}).paddingLeft]`),
      [null, "auto", "1180px", "24px"]);
    assert.deepEqual(await evaluate(box(panel)), [0, 0, 1500, 420]);
    assert.equal((await evaluate<number[]>(box(content)))[2], 1180, "the document keeps its width in a wide tab");

    // The plugin is reloaded with a view that asks for the tab: the content has the whole tab, margins gone.
    await evaluate("rpcFixture.push({ kind: 'rpcClosed', connection: 'c1', reason: 'closed' })");
    await evaluate("rpcFixture.push({ kind: 'update', revision: 2, html: '<p>x</p>', script: '/plugin/k/two/board.js', scriptProblem: '', layout: 'fill', title: 'Board', statusText: '', actions: false, state: 'ready' })");
    // The new script has its own connection: what is measured below is what it drew.
    await wait(`${panel}.dataset.layout === 'fill' && rpcFixture.state.connections === 2 && ${drawn}`, "the tab of the reloaded plugin fills");
    assert.deepEqual(await evaluate(box(content)), [0, 0, 1500, 420], "the content is the tab, in a pane that is not the window");
    // What a script does to fill it: a root as high as what holds it, which scrolls what is larger. No measure of the window.
    await evaluate(`(() => { const root = ${board}; root.style.height = '100%'; root.style.overflow = 'auto';
      const tall = document.createElement('div'); tall.style.height = '3000px'; root.append(tall);
      const last = document.createElement('button'); last.id = 'last'; last.textContent = 'Last'; root.append(last); })()`);
    assert.deepEqual(await evaluate(box(board)), [0, 0, 1500, 420], "a root of height 100% has the height of the tab");
    // The tab does not scroll, whatever asks: a wheel has nothing to scroll, and neither a script nor a focus moves it.
    assert.deepEqual(await evaluate(`(() => { const tab = ${panel}; tab.scrollTop = 500; document.getElementById('last').focus();
      return [tab.scrollTop, getComputedStyle(tab).overflowY, ${board}.scrollTop > 0, document.scrollingElement.scrollTop]; })()`), [0, "clip", true, 0],
      "what is larger than the tab scrolls inside the content");
    assert.deepEqual(await evaluate(box(content)), [0, 0, 1500, 420], "the content did not move in its tab");
    // What a script places itself is placed in the tab: the four edges of the content are those of the tab.
    assert.deepEqual(await evaluate(`(() => { const layer = document.createElement('div'); layer.id = 'layer'; layer.style.cssText = 'position:absolute;inset:0'; ${board}.append(layer);
      const r = layer.getBoundingClientRect(); return [r.left, r.top, r.width, r.height].map(Math.round); })()`), [0, 0, 1500, 420]);
    // The split is moved: the content follows its pane.
    await evaluate("document.getElementById('pane').style.cssText = 'width:900px;height:250px'");
    assert.deepEqual(await evaluate(`[${box(content)}, ${box(board)}]`), [[0, 0, 900, 250], [0, 0, 900, 250]]);

    // A plugin that is not running shows its placeholder as any tab does; back with a view that is a document, the tab is one again.
    await evaluate("rpcFixture.push({ kind: 'state', state: 'plugin_stopped' })");
    await wait(`${panel}.dataset.phase === 'stopped'`, "the plugin stopped");
    assert.equal(await evaluate(`${panel}.dataset.layout ?? null`), null, "a placeholder is laid out as in every tab");

    // A canvas that fills its tab from the start: the answer to its opening says so.
    await open("fill");
    assert.deepEqual(await evaluate(`[${panel}.dataset.layout, ${box(content)}]`), ["fill", [0, 0, 1500, 420]]);
    // A fragment that starts with a heading: the margin of the heading stays inside the content, which keeps the edges of its tab.
    await evaluate("rpcFixture.push({ kind: 'update', revision: 2, html: '<h2>Heading</h2><p>text</p>', script: '', scriptProblem: '', layout: 'fill', title: 'Board', statusText: '', actions: false, state: 'ready' })");
    await wait(`${content}?.querySelector('h2')?.textContent === 'Heading'`, "the fragment is drawn");
    assert.deepEqual(await evaluate(`[${box(panel)}, ${box(content)}, ${content}.querySelector('h2').getBoundingClientRect().top > 0]`), [[0, 0, 1500, 420], [0, 0, 1500, 420], true]);
    // A script that fails shows the error of the window, which no script lays out: in a pane too small for it, it scrolls, and its button is reached.
    await evaluate("document.getElementById('pane').style.height = '120px'");
    await evaluate("rpcFixture.push({ kind: 'update', revision: 3, html: '<p>x</p>', script: '/plugin/k/three/broken.js', scriptProblem: '', layout: 'fill', title: 'Board', statusText: '', actions: false, state: 'ready' })");
    await wait(`${content}?.querySelector(':scope > .plugin-script-failure button')`, "the failure of the script is shown");
    assert.deepEqual(await evaluate(`(() => { const surface = ${content}, button = surface.querySelector('.plugin-script-failure button');
      const before = surface.scrollHeight > surface.clientHeight; button.scrollIntoView({ block: 'nearest' });
      const r = button.getBoundingClientRect(); return [${panel}.dataset.layout, before, r.top >= 0 && r.bottom <= 121, ${panel}.scrollTop]; })()`), ["fill", true, true, 0]);
    await evaluate("document.getElementById('pane').style.height = '420px'");
    // Its plugin is reloaded with a view that is a document again.
    await evaluate("rpcFixture.push({ kind: 'update', revision: 4, html: '<p>x</p>', script: '', scriptProblem: '', layout: '', title: 'Board', statusText: '', actions: false, state: 'ready' })");
    await wait(`${panel}.dataset.layout === undefined && ${content}?.textContent === 'x'`, "the tab is a document again");
    assert.deepEqual(await evaluate(`[getComputedStyle(${panel}).overflowY, getComputedStyle(${content}).maxWidth]`), ["auto", "1180px"]);
  } finally {
    if (socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify({ id: 9999, method: "Browser.close" }));
    socket?.close();
    await endBrowser(browser);
    await rm(root, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  }
});
