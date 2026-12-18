import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import { build } from "esbuild";
import { browserBaseArgs, browserExecutable, endBrowser, waitForBrowserPort } from "../browserTarget";
import { devToolsAnswerLimit, pageWaitLimit, testLimit, testLimitRanOut } from "../testTime";

const edge = browserExecutable;

test("the window of the sub-projects shows each entry, hides one, edits one, adds a folder and creates a label of the map", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  const root = await mkdtemp(join(tmpdir(), "codealta-subprojects-"));
  let browser: ReturnType<typeof spawn> | undefined;
  let socket: WebSocket | undefined;
  try {
    await build({ entryPoints: [fileURLToPath(new URL("./subProjects.mount.tsx", import.meta.url))], outfile: join(root, "fixture.js"), bundle: true, platform: "browser", format: "iife", loader: { ".css": "empty" } });
    const page = join(root, "fixture.html");
    await writeFile(page, '<!doctype html><html><head><meta charset="utf-8"></head><body style="margin:0"><div id="root"></div><script src="fixture.js"></script></body></html>');
    browser = spawn(edge!, [...browserBaseArgs, `--user-data-dir=${join(root, "profile")}`, "--remote-debugging-port=0", "about:blank"], { stdio: ["ignore", "ignore", "pipe"], windowsHide: true });
    const port = await waitForBrowserPort(join(root, "profile"), browser);
    const pages: { type?: string; webSocketDebuggerUrl?: string }[] = await (await fetch(`http://127.0.0.1:${port}/json/list`, { signal: AbortSignal.timeout(testLimit(10_000)) })).json();
    socket = new WebSocket(pages.find(value => value.type === "page")!.webSocketDebuggerUrl!);
    await new Promise<void>((resolve, reject) => { socket!.addEventListener("open", () => resolve(), { once: true }); socket!.addEventListener("error", () => reject(Error("browser unavailable")), { once: true }); });
    let sequence = 0;
    const command = (method: string, params: object = {}) => new Promise<{ result?: { value?: unknown }; exceptionDetails?: unknown }>((resolve, reject) => {
      const id = ++sequence, timer = setTimeout(() => reject(Error(testLimitRanOut(devToolsAnswerLimit, `the answer to ${method}`))), devToolsAnswerLimit);
      const reply = (event: MessageEvent) => {
        const message = JSON.parse(String(event.data)); if (message.id !== id) return;
        socket!.removeEventListener("message", reply); clearTimeout(timer);
        if (message.error) reject(Error(`${method}: ${JSON.stringify(message.error)}`)); else resolve(message.result ?? {});
      };
      socket!.addEventListener("message", reply); socket!.send(JSON.stringify({ id, method, params }));
    });
    const evaluate = async (expression: string) => {
      const result = await command("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
      assert.equal(result.exceptionDetails, undefined, JSON.stringify(result.exceptionDetails));
      return result.result?.value;
    };
    const until = (condition: string) => evaluate(`new Promise(resolve => { const end = Date.now() + ${pageWaitLimit}; (function check() {
      if (${condition}) resolve(true); else if (Date.now() > end) resolve(false); else setTimeout(check, 20); })(); })`);
    const calls = async () => await evaluate("[...window.calls]") as string[];
    const click = (selector: string) => evaluate(`(() => { const element = document.querySelector(${JSON.stringify(selector)}); element?.click(); return !!element; })()`);
    // A value typed as React reads it: through the setter of the element, then the event of an input.
    const type = (selector: string, value: string) => evaluate(`(() => { const element = document.querySelector(${JSON.stringify(selector)});
      Object.getOwnPropertyDescriptor(Object.getPrototypeOf(element), "value").set.call(element, ${JSON.stringify(value)});
      element.dispatchEvent(new Event("input", { bubbles: true })); return true; })()`);
    await command("Page.enable");
    await command("Emulation.setDeviceMetricsOverride", { width: 1300, height: 900, deviceScaleFactor: 1, mobile: false });
    await command("Page.navigate", { url: pathToFileURL(page).href });
    assert.equal(await until(`document.querySelectorAll(".subprojects-row").length === 5`), true);

    // Each entry says what it is; a folder that is not there cannot be shown, and the map says what it leaves out.
    assert.deepEqual(await evaluate(`[...document.querySelectorAll(".subprojects-row")].map(row => row.dataset.state)`), ["shown", "hidden", "optional", "shown", "missing"]);
    assert.equal(await evaluate(`document.querySelector('.subprojects-row[data-state="missing"] input').disabled`), true);
    assert.match(await evaluate(`document.querySelector(".subprojects-problems").textContent`) as string, /1 problem/);
    assert.match(await evaluate(`document.querySelector(".subprojects-summary").textContent`) as string, /2 shown, 1 hidden, 1 optional, 1 unavailable/);
    // A nested map: the window names the repository above, and an entry with a map of its own says how many sub-projects it has.
    assert.equal(await evaluate(`document.querySelector(".subprojects-repository").textContent`), "platform › contoso");
    assert.equal(await evaluate(`[...document.querySelectorAll(".subprojects-chip[data-nested]")].map(chip => chip.textContent.trim()).join("|")`), "2 sub-projects");

    // The switch of a hidden entry shows it again, for the user only.
    assert.equal(await click('.subprojects-row[data-state="hidden"] input'), true);
    assert.equal(await until(`window.calls.includes("show web true")`), true);
    assert.ok((await calls()).includes("changed"));

    // An entry selected shows its form: a name and its folder only for its sessions, saved together.
    assert.equal(await click(".subprojects-row-main"), true);
    assert.equal(await until(`document.querySelector(".subprojects-form input")?.value === "Billing"`), true);
    await type(".subprojects-form input", "Billing service");
    assert.equal(await evaluate(`(() => { const box = [...document.querySelectorAll(".subprojects-form label")].find(label => label.textContent.includes("write only")); box.querySelector("input").click(); return true; })()`), true);
    assert.equal(await until(`!document.querySelector(".subprojects-form button[type=submit]").disabled`), true);
    assert.equal(await click(".subprojects-form button[type=submit]"), true);
    assert.equal(await until(`window.calls.some(call => call.startsWith("update billing"))`), true);
    assert.equal((await calls()).find(call => call.startsWith("update billing")), "update billing name=Billing service labels=- write=folder");

    // The folders that could be added leave out those the map declares.
    assert.equal(await click('.subprojects-tab[data-tab="add"]'), true);
    assert.equal(await until(`document.querySelectorAll(".subprojects-candidates li").length === 1`), true);
    assert.match(await evaluate(`document.querySelector(".subprojects-candidates li").textContent`) as string, /apps\/admin/);
    assert.equal(await click(".subprojects-candidates input"), true);
    assert.equal(await until(`[...document.querySelectorAll(".subprojects-add button")].some(button => button.textContent.trim() === "Add the folder")`), true,
      String(await evaluate(`[...document.querySelectorAll(".subprojects-add button")].map(button => button.textContent).join("|")`)));
    assert.equal(await evaluate(`(() => { const add = [...document.querySelectorAll(".subprojects-add button")].find(button => button.textContent.trim() === "Add the folder"); add.click(); return !!add; })()`), true);
    assert.equal(await until(`window.calls.includes("add apps/admin")`), true);

    // A new label of the map gets its key from its name.
    assert.equal(await click('.subprojects-tab[data-tab="labels"]'), true);
    assert.equal(await until(`!!document.querySelector(".subprojects-new-label")`), true);
    assert.equal(await click(".subprojects-new-label"), true);
    assert.equal(await until(`!!document.querySelector(".subprojects-form input")`), true);
    await type(".subprojects-form input", "Front end");
    assert.equal(await until(`[...document.querySelectorAll(".subprojects-form input")][1]?.value === "front-end"`), true);
    assert.equal(await click(".subprojects-form button[type=submit]"), true);
    assert.equal(await until(`window.calls.includes("label front-end Front end remove=false")`), true);

    // The artifacts that came from outside have a tab of their own: one is hidden and shown by its switch, for the user only.
    assert.equal(await evaluate(`document.querySelector('.subprojects-tab[data-tab="artifacts"]').textContent`), "Artifacts2");
    assert.equal(await click('.subprojects-tab[data-tab="artifacts"]'), true);
    const artifacts = `[...document.querySelectorAll(".subprojects-installed .subprojects-row")].map(row => [row.querySelector("strong").textContent, row.dataset.state, row.querySelector("input").checked, row.querySelector(".subprojects-row-main").disabled, row.querySelector("input").getAttribute("aria-label")].join("|"))`;
    assert.equal(await until(`${artifacts}.length === 2`), true);
    assert.deepEqual(await evaluate(artifacts), ["Vendor deck|shown|true|false|Hide Vendor deck", "notes|hidden|false|true|Show notes"]);
    const changed = (await calls()).filter(call => call === "changed").length;
    assert.equal(await click(".subprojects-installed .subprojects-row:nth-child(1) input"), true);
    assert.equal(await until(`${artifacts}[0] === "Vendor deck|hidden|false|true|Show Vendor deck"`), true, JSON.stringify(await evaluate(artifacts)));
    assert.equal((await calls()).includes("showInstalled id-deck false"), true);
    assert.equal((await calls()).filter(call => call === "changed").length, changed + 1, "The window reads the projects again.");
    assert.equal(await click(".subprojects-installed .subprojects-row:nth-child(2) input"), true);
    assert.equal(await until(`${artifacts}[1] === "notes|shown|true|false|Hide notes"`), true, JSON.stringify(await evaluate(artifacts)));
    // A shown one is found in the Explorer from its row.
    assert.equal(await click(".subprojects-installed .subprojects-row:nth-child(2) .subprojects-row-main"), true);
    assert.equal((await calls()).includes("project id-notes"), true);

    // Escape closes the window through its host, which then knows it is closed: the browser alone would only hide it.
    // This page had no real press, so the browser does not let it cancel the Escape and closes the dialog all the
    // same, as it does for a second Escape in the application: the window, which this host keeps, is shown again.
    const escape = async () => {
      await command("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
      await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    };
    const shown = `document.querySelector("dialog.subprojects-dialog")?.open === true`;
    await escape();
    assert.equal(await until(`window.calls.includes("close")`), true, "Escape asks the host to close the window.");
    assert.equal(await until(shown), true, "The window that its host keeps is not left hidden.");
    await escape();
    assert.equal(await until(`window.calls.filter(call => call === "close").length === 2`), true, "Each Escape asks the host again.");
    assert.equal(await until(shown), true, "The window that its host keeps is not left hidden.");
  } finally {
    // Edge's launcher can exit while the browser it started goes on: the browser itself is asked to close.
    if (socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify({ id: 9999, method: "Browser.close" }));
    socket?.close(); await endBrowser(browser); await rm(root, { recursive: true, force: true, maxRetries: 8, retryDelay: 100 });
  }
});
