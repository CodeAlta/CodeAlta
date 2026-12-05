import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import { build } from "esbuild";
import { browserBaseArgs, browserCommands, browserExecutable, endBrowser, waitForBrowserPort } from "../browserTarget";
import { pageWaitLimit, testLimit } from "../testTime";

// The row of a project in headless Edge. A form the menu of the row opened beside it (its labels, its pseudonymization,
// its sandbox) goes when what offers it goes, and is not there again by itself when that is offered again.
test("a form beside the row of a project goes with what offers it, and does not come back by itself", { skip: !browserExecutable, timeout: testLimit(90_000) }, async () => {
  const root = await mkdtemp(join(tmpdir(), "codealta-project-row-forms-"));
  let browser: ReturnType<typeof spawn> | undefined, socket: WebSocket | undefined;
  try {
    await build({ entryPoints: [fileURLToPath(new URL("./projectRowForms.mount.tsx", import.meta.url))], outfile: join(root, "fixture.js"), bundle: true, platform: "browser", format: "iife" });
    await writeFile(join(root, "style.css"), await readFile(new URL("../../node_modules/@blueprintjs/core/lib/css/blueprint.css", import.meta.url), "utf8")
      + await readFile(new URL("../style.css", import.meta.url), "utf8") + await readFile(new URL("./explorer.css", import.meta.url), "utf8"));
    const page = join(root, "fixture.html");
    await writeFile(page, '<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="style.css"></head><body><div id="root"></div><script src="fixture.js"></script></body></html>');
    browser = spawn(browserExecutable!, [...browserBaseArgs, `--user-data-dir=${join(root, "profile")}`, "--remote-debugging-port=0", "about:blank"], { stdio: ["ignore", "ignore", "pipe"], windowsHide: true });
    const port = await waitForBrowserPort(join(root, "profile"), browser);
    const pages = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json() as { type: string; webSocketDebuggerUrl: string }[];
    socket = new WebSocket(pages.find(tab => tab.type === "page")!.webSocketDebuggerUrl);
    await new Promise<void>((resolve, reject) => { socket!.addEventListener("open", () => resolve(), { once: true }); socket!.addEventListener("error", reject, { once: true }); });
    const exceptions: string[] = [];
    const command = browserCommands(browser, socket, value => {
      if (value.method === "Runtime.exceptionThrown") exceptions.push(value.params.exceptionDetails.exception?.description ?? value.params.exceptionDetails.text);
    });
    const evaluate = async (expression: string) => {
      const value = await command("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
      assert.equal(value.exceptionDetails, undefined, JSON.stringify(value.exceptionDetails)); return value.result?.value;
    };
    const until = async (condition: string, what: string) => assert.equal(await evaluate(`new Promise(resolve=>{const end=Date.now()+${pageWaitLimit};const tick=()=>{let ok=false;try{ok=!!(${condition})}catch{}if(ok)resolve(true);else if(Date.now()>end)resolve(false);else setTimeout(tick,20)};tick()})`),
      true, `${what} (not within ${pageWaitLimit} ms); ${exceptions.join("\n")}`);
    const frames = `new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true)))))`;
    const entry = (text: string) => `[...document.querySelectorAll('[role="menuitem"]')].find(item => item.textContent.trim() === ${JSON.stringify(text)})`;

    await command("Page.enable"); await command("Runtime.enable");
    await command("Page.navigate", { url: pathToFileURL(page).href });
    await until(`!!document.querySelector('.project-actions-trigger') && !!window.rowForms`, "the row of the project with its menu button");

    for (const [form, label, shown] of [["labels", "Labels…", `document.querySelector('.row-form[data-form="labels"]')`],
      ["security", "Pseudonymize the project…", `document.querySelector('.row-form[data-form="security"]')`],
      ["sandbox", "Sandbox…", `document.querySelector('.sandbox-project-form')`]] as const) {
      await evaluate(`document.querySelector('.project-actions-trigger').click()`);
      await until(`!!${entry(label)}`, `the menu of the project with ${label}`);
      await evaluate(`${entry(label)}.click()`);
      await until(`!!${shown}`, `the form of ${form}, beside the row`);
      // What offers the form goes: the form goes with it, and the menu no longer has its entry.
      await evaluate(`rowForms.offer({ ${form}: false })`);
      await until(`!${shown}`, `the form of ${form} gone with what offers it`);
      await evaluate(`document.querySelector('.project-actions-trigger').click()`);
      await until(`!!${entry("Rename project…")}`, "the menu of the project");
      assert.equal(await evaluate(`!!${entry(label)}`), false, `${label} is not offered`);
      await command("Input.dispatchKeyEvent", { type: "rawKeyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
      await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
      await until(`!${entry("Rename project…")}`, "the menu closed");
      // Offered again, nothing opens by itself: the form is asked for from the menu.
      await evaluate(`rowForms.offer({ ${form}: true })`);
      await evaluate(frames);
      assert.equal(await evaluate(`!!${shown}`), false, `the form of ${form} does not come back by itself`);
      await evaluate(`document.querySelector('.project-actions-trigger').click()`);
      await until(`!!${entry(label)}`, `${label} offered again`);
      await evaluate(`${entry(label)}.click()`);
      await until(`!!${shown}`, `the form of ${form}, asked for again`);
      // One form at a time: the next one takes its place.
    }
    assert.equal(await evaluate(`document.querySelectorAll('.row-form').length`), 0, "the form of the sandbox took the place of the others");

    // An archived project is offered neither its sandbox nor its pseudonymization: their form goes when it is archived,
    // and does not come back with the project.
    for (const [label, shown] of [["Sandbox…", `document.querySelector('.sandbox-project-form')`],
      ["Pseudonymize the project…", `document.querySelector('.row-form[data-form="security"]')`]] as const) {
      if (!await evaluate(`!!${shown}`)) {
        await evaluate(`document.querySelector('.project-actions-trigger').click()`);
        await until(`!!${entry(label)}`, `the menu of the project with ${label}`);
        await evaluate(`${entry(label)}.click()`);
      }
      await until(`!!${shown}`, `the form of ${label}`);
      await evaluate(`rowForms.archive(true)`);
      await until(`!${shown}`, `the form of ${label} gone with the archived project`);
      await evaluate(`rowForms.archive(false)`);
      await evaluate(frames);
      assert.equal(await evaluate(`!!${shown}`), false, `the form of ${label} does not come back with the project`);
    }
    assert.deepEqual(exceptions, []);
  } finally {
    if (socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify({ id: 9999, method: "Browser.close" }));
    socket?.close();
    await endBrowser(browser);
    await rm(root, { recursive: true, force: true, maxRetries: 5 }).catch(() => { });
  }
});
