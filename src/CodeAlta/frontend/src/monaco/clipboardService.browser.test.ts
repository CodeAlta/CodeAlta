import assert from "node:assert/strict";
import test from "node:test";
import type { Plugin } from "esbuild";
import { edge, withCanvas } from "../statistics/browserHarness";
import { testLimit } from "../testTime";

// The policy of the page refuses a worker made from a blob: Monaco computes the diff in the page, and says so.
const noWorker: Plugin = { name: "no-worker", setup(bundle) {
  bundle.onResolve({ filter: /^monaco-editor\/.*\?worker$/ }, args => ({ path: args.path, namespace: "no-worker" }));
  bundle.onLoad({ filter: /.*/, namespace: "no-worker" }, () => ({ loader: "js", contents: "export default class { constructor() { throw new Error('no worker in this page'); } }" }));
} };

// Runs in the page before its own scripts: Monaco takes the browser for WebKit, and the clipboard records its calls and
// refuses `write`, as WebKit does without a gesture.
const imitateWebKitScript = `
  Object.defineProperty(navigator, "userAgent", { get: () => "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/26.0 Safari/605.1.15" });
  window.clipboardCalls = [];
  window.unhandled = [];
  window.addEventListener("unhandledrejection", event => window.unhandled.push(String(event.reason)));
  Object.defineProperty(navigator, "clipboard", { value: {
    write: () => { window.clipboardCalls.push("write"); return Promise.reject(new DOMException("refused", "NotAllowedError")); },
    writeText: async text => { window.clipboardCalls.push("writeText " + text); },
    readText: async () => "",
  } });`;

test("in WebKit, clicks and keys in an editor write nothing to the clipboard, and a copy writes its text once", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.command("Page.addScriptToEvaluateOnNewDocument", { source: imitateWebKitScript });
    await page.command("Page.reload");
    await page.until("window.clipboardCalls && window.clipboardFixture?.ready()", "the mark of the removed line");

    await page.click(".editor.modified .view-line > span > span");
    await page.key("ArrowDown", 40);
    await page.click(".editor.modified .view-line > span > span");
    assert.deepEqual(await page.evaluate("clipboardCalls"), [], "before a copy");

    // The pointer over the removed line shows its mark, whose menu copies the line.
    const at = await page.evaluate<{ x: number; y: number }>(`(() => { const box = document.querySelector(".view-lines.line-delete").getBoundingClientRect();
      return { x: box.x + 20, y: box.y + box.height / 2 }; })()`);
    await page.command("Input.dispatchMouseEvent", { type: "mouseMoved", ...at });
    await page.until(`document.querySelector(".lightbulb-glyph").style.visibility === "visible"`, "the mark under the pointer");
    await page.click(".lightbulb-glyph");
    await page.key("Enter", 13, "\r");
    await page.until("clipboardCalls.length > 0", "the copy");
    assert.deepEqual(await page.evaluate("clipboardCalls"), ["writeText removed line\n"]);
    assert.deepEqual(await page.evaluate("unhandled"), []);

    // What the fixture itself causes: no worker, and the icon font inside the stylesheet that Monaco publishes.
    const problems = page.problems.filter(problem => !/^security: Loading the font 'data:|web worker|no worker in this page/.test(problem));
    page.problems.splice(0, page.problems.length, ...problems);
  }, { entry: "../monaco/clipboardService.mount.ts", fixture: "clipboardFixture", width: 900, height: 400, styles: ["../../node_modules/monaco-editor/min/vs/editor/editor.main.css"], plugins: [noWorker] });
});
