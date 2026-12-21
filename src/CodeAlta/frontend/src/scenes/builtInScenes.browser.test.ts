// The scenes CodeAlta ships (`src/CodeAlta/BuiltinScenes`), each drawn in a real browser by the backdrop of the window:
// its shader compiles in WebGL1 and draws a frame, its picture is the right way up, and its thumbnail shows that frame.
//
// The thumbnails are made here too. After a change to a scene, write them again from this folder's `frontend` root with
//   CODEALTA_UPDATE_SCENE_PREVIEWS=1 node --import tsx --test src/scenes/builtInScenes.browser.test.ts
// (PowerShell: `$env:CODEALTA_UPDATE_SCENE_PREVIEWS = "1"` first), look at them, then run the test without the variable.
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { readdirSync } from "node:fs";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { createServer } from "node:http";
import type { AddressInfo } from "node:net";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { build } from "esbuild";
import { blueprintPaletteVariables } from "../blueprintPalette";
import { browserBaseArgs, browserCommands, browserExecutable, endBrowser, waitForBrowserPort } from "../browserTarget";
import { pageWaitLimit, testLimit } from "../testTime";
import { precheckSceneShader } from "./sceneShaderPrecheck";

const scenesRoot = fileURLToPath(new URL("../../../BuiltinScenes/", import.meta.url));
const sceneIds = readdirSync(scenesRoot, { withFileTypes: true }).filter(entry => entry.isDirectory()).map(entry => entry.name).sort();
const updateIds = process.env.CODEALTA_SCENE_PREVIEW_IDS?.split(",");
const updatePreviews = /^(1|true)$/iu.test(process.env.CODEALTA_UPDATE_SCENE_PREVIEWS ?? "");
/** The most a thumbnail of a built-in scene weighs. */
const maximumPreviewBytes = 35 * 1024;
const contentTypes: Readonly<Record<string, string>> = { html: "text/html; charset=utf-8", js: "text/javascript; charset=utf-8", css: "text/css; charset=utf-8", json: "application/json",
  svg: "image/svg+xml", webp: "image/webp", png: "image/png", jpg: "image/jpeg", frag: "text/plain; charset=utf-8" };

type Frame = Readonly<{ width: number; height: number; covered: number; opaque: number; darkest: number; brightest: number; upright: number | null; flipped: number | null }>;
type Descriptor = Readonly<{ preview?: string; image?: Readonly<{ src: string }>; shader?: Readonly<{ preset: string; mode?: string; src?: string }> }>;

test("every built-in scene draws in the window: its shader compiles in WebGL1, its picture is upright and its thumbnail shows it", { skip: !browserExecutable, timeout: testLimit(420_000) }, async context => {
  assert.ok(sceneIds.length > 0, `no scene under ${scenesRoot}`);
  const root = await mkdtemp(join(tmpdir(), "codealta-built-in-scenes-"));
  let browser: ReturnType<typeof spawn> | undefined;
  let socket: WebSocket | undefined;
  // The page and the files of the scenes come from a server of this machine: a page of a file cannot fetch a shader or a picture.
  const pageFiles = new Map<string, string | Buffer>();
  const server = createServer((request, response) => {
    const path = new URL(request.url ?? "/", "http://localhost").pathname;
    const scene = /^\/scenes\/([a-z0-9-]+)\/([A-Za-z0-9._-]+)$/u.exec(path);
    const send = (body: string | Buffer) => { response.writeHead(200, { "content-type": contentTypes[path.slice(path.lastIndexOf(".") + 1)] ?? "application/octet-stream", "cache-control": "no-store" }); response.end(body); };
    if (scene && sceneIds.includes(scene[1]) && !scene[2].startsWith(".")) readFile(join(scenesRoot, scene[1], scene[2])).then(send, () => { response.writeHead(404); response.end(); });
    else if (pageFiles.has(path)) send(pageFiles.get(path)!);
    else { response.writeHead(404); response.end(); }
  });
  try {
    await build({ entryPoints: [fileURLToPath(new URL("./builtInScenes.mount.tsx", import.meta.url))], outfile: join(root, "fixture.js"),
      bundle: true, platform: "browser", format: "iife", define: { "process.env.NODE_ENV": '"development"' },
      plugins: [{ name: "no-host", setup(bundle) {
        bundle.onResolve({ filter: /^#neoastra$/ }, () => ({ path: "neoastra", namespace: "no-host" }));
        bundle.onLoad({ filter: /.*/, namespace: "no-host" }, () => ({ contents: "export const boot = {};", loader: "js" }));
      } }] });
    pageFiles.set("/fixture.js", await readFile(join(root, "fixture.js")));
    // The styles of the window, and the canvas shown at once: a capture does not wait for it to fade in.
    pageFiles.set("/style.css", blueprintPaletteVariables(await readFile(new URL("../../node_modules/@blueprintjs/core/lib/css/blueprint.css", import.meta.url), "utf8"))
      + await readFile(new URL("../style.css", import.meta.url), "utf8") + await readFile(new URL("./scenes.css", import.meta.url), "utf8")
      + "html, body { margin: 0; overflow: hidden; } .scene-backdrop-canvas { transition: none !important; }");
    pageFiles.set("/fixture.html", '<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="style.css"></head><body><div id="root"></div><script src="fixture.js"></script></body></html>');
    await new Promise<void>(resolve => server.listen(0, "127.0.0.1", resolve));
    const origin = `http://127.0.0.1:${(server.address() as AddressInfo).port}`;

    browser = spawn(browserExecutable!, [...browserBaseArgs, "--enable-unsafe-swiftshader", `--user-data-dir=${join(root, "profile")}`, "--remote-debugging-port=0", "about:blank"],
      { stdio: ["ignore", "ignore", "pipe"], windowsHide: true });
    const port = await waitForBrowserPort(join(root, "profile"), browser);
    const pages: { type?: string; webSocketDebuggerUrl?: string }[] = await (await fetch(`http://127.0.0.1:${port}/json/list`, { signal: AbortSignal.timeout(testLimit(10_000)) })).json();
    socket = new WebSocket(pages.find(value => value.type === "page")!.webSocketDebuggerUrl!);
    await new Promise<void>((resolve, reject) => { socket!.addEventListener("open", () => resolve(), { once: true }); socket!.addEventListener("error", () => reject(Error("browser unavailable")), { once: true }); });
    const problems: string[] = [];
    const command = browserCommands(browser, socket, message => {
      if (message.method === "Runtime.exceptionThrown") problems.push(JSON.stringify(message.params.exceptionDetails));
      if (message.method === "Runtime.consoleAPICalled" && message.params.type === "error") problems.push(JSON.stringify(message.params.args));
    });
    const evaluate = async <T,>(expression: string): Promise<T> => {
      const result = await command("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
      assert.equal(result.exceptionDetails, undefined, JSON.stringify(result.exceptionDetails));
      return result.result?.value as T;
    };
    const wait = (condition: string) => evaluate<boolean>(`new Promise(resolve => { const end = Date.now() + ${pageWaitLimit}; (function check() {
      if (${condition}) resolve(true); else if (Date.now() > end) resolve(false); else requestAnimationFrame(check); })(); })`);
    const frames = () => evaluate("new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))");
    await command("Runtime.enable");
    await command("Page.enable");
    await command("Emulation.setDeviceMetricsOverride", { width: 1280, height: 720, deviceScaleFactor: 1, mobile: false });
    await command("Page.navigate", { url: `${origin}/fixture.html` });
    assert.equal(await wait("!!window.builtInScenes"), true, problems.join("\n"));
    const webgl = await evaluate<boolean>("!!document.createElement('canvas').getContext('webgl')");
    if (!webgl) context.diagnostic("This browser has no WebGL: the shaders of the scenes were not compiled.");

    let shown = 0;
    for (const id of sceneIds) await context.test(id, async () => {
      const folder = join(scenesRoot, id);
      const descriptor: Descriptor = JSON.parse(await readFile(join(folder, "scene.json"), "utf8"));
      const shader = descriptor.shader, vector = descriptor.image?.src.endsWith(".svg") === true, stamp = String(++shown);
      problems.length = 0;
      // The shader of the scene passes the check of the window before the window is asked to compile it.
      if (shader?.preset === "custom") assert.deepEqual(precheckSceneShader(await readFile(join(folder, shader.src!), "utf8")), { ok: true, errors: [] });

      await evaluate(`builtInScenes.show(${JSON.stringify(id)}, ${JSON.stringify(descriptor)}, ${JSON.stringify(stamp)})`);
      const backdrop = "document.querySelector('.scene-backdrop')";
      assert.equal(await wait(`${backdrop}?.dataset.scene === ${JSON.stringify(`builtin:${id}`)}`), true, "the scene is shown");
      if (shader && webgl) {
        assert.equal(await wait(`['running', 'failed'].includes(${backdrop}.dataset.shader)`), true, `the shader neither runs nor fails: ${await evaluate(`${backdrop}.dataset.shader`)}`);
        assert.equal(await evaluate(`${backdrop}.dataset.shader`), "running", `the shader does not compile: ${await evaluate(`${backdrop}.title`)}`);
      }
      // The picture the page shows itself (a composite shader that runs draws it instead) is decoded before the capture.
      assert.equal(await wait(`[...${backdrop}.querySelectorAll('img')].every(image => image.complete)`), true, "the picture loads");
      assert.equal(await evaluate(`Promise.all([...${backdrop}.querySelectorAll('img')].map(image => image.decode().then(() => true, () => false))).then(all => all.every(Boolean))`), true, "the picture decodes");

      const frame = await evaluate<Frame | null>("builtInScenes.draw()");
      if (shader && webgl) {
        assert.ok(frame, "a frame is drawn");
        assert.deepEqual([frame.width, frame.height], [1280, 720], "the frame has the size of the page");
        assert.ok(frame.covered > 0 && frame.brightest > frame.darkest, `the frame is not empty: ${JSON.stringify(frame)}`);
        if (shader.mode === "composite") assert.equal(frame.opaque, 1, "a composite shader paints the whole frame");
        // Over a vector picture the shader only adds: the page keeps drawing the picture itself, sharp at any size.
        else if (vector) assert.ok(frame.opaque < 0.5, `the overlay leaves the vector picture to the page: ${JSON.stringify(frame)}`);
        if (frame.upright !== null && frame.flipped !== null)
          assert.ok(frame.upright < 0.12 && frame.upright < frame.flipped, `the frame is the picture of the scene, the right way up: ${JSON.stringify(frame)}`);
      }
      await frames();
      const capture: string = (await command("Page.captureScreenshot", { format: "png", clip: { x: 0, y: 0, width: 1280, height: 720, scale: 1 } })).data;

      assert.ok(descriptor.preview, "the scene names its thumbnail");
      if (updatePreviews && (!updateIds || updateIds.includes(id))) {
        assert.ok(!shader || webgl, "cannot update the thumbnail of a shader scene without WebGL");
        const made = await evaluate<{ data: string; bytes: number } | null>(`builtInScenes.encode(${JSON.stringify(capture)}, ${maximumPreviewBytes})`);
        assert.ok(made, `no WebP of the thumbnail fits in ${maximumPreviewBytes} bytes`);
        await writeFile(join(folder, descriptor.preview), Buffer.from(made.data, "base64"));
      }
      // The thumbnail in the repository is this frame: the same picture, not one of another scene or of an older design.
      const kept = await evaluate<{ difference: number; correlation: number; width: number; height: number }>(
        `builtInScenes.compare(${JSON.stringify(capture)}, ${JSON.stringify(`scenes/${id}/${descriptor.preview}?v=${stamp}-${Date.now()}`)})`);
      assert.deepEqual([kept.width, kept.height], [480, 270], "the thumbnail is 480 by 270");
      if (!shader || webgl)
        assert.ok(kept.difference < 0.03 && kept.correlation > 0.9, `the thumbnail shows the scene as it is drawn (capture it again after a change): ${JSON.stringify(kept)}`);
      assert.deepEqual(problems, [], "no browser errors");
    });
  } finally {
    if (socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify({ id: 9999, method: "Browser.close" }));
    socket?.close();
    await endBrowser(browser);
    await new Promise(resolve => server.close(resolve));
    await rm(root, { recursive: true, force: true, maxRetries: 8, retryDelay: 100 });
  }
});
