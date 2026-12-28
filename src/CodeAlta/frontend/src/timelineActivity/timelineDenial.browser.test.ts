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

test("denied outside-sandbox and tool permission replies are visible directly in the chat timeline, folded and expanded, and open the tool dialog", { skip: !browserExecutable, timeout: testLimit(90_000) }, async () => {
  const root = await mkdtemp(join(tmpdir(), "codealta-timeline-denial-"));
  let browser: ReturnType<typeof spawn> | undefined;
  let socket: WebSocket | undefined;
  try {
    await build({
      entryPoints: [fileURLToPath(new URL("./timelineDenial.mount.tsx", import.meta.url))],
      outfile: join(root, "fixture.js"),
      bundle: true, platform: "browser", format: "iife", define: { "process.env.NODE_ENV": '"development"' },
      plugins: [{ name: "no-host", setup(bundle) {
        bundle.onResolve({ filter: /^#neoastra$/ }, () => ({ path: "neoastra", namespace: "no-host" }));
        bundle.onLoad({ filter: /.*/, namespace: "no-host" }, () => ({ contents: "export const workspace = {};", loader: "js" }));
      } }],
    });
    await writeFile(join(root, "style.css"),
      blueprintPaletteVariables(await readFile(new URL("../../node_modules/@blueprintjs/core/lib/css/blueprint.css", import.meta.url), "utf8"))
      + await readFile(new URL("../style.css", import.meta.url), "utf8")
      + await readFile(new URL("./timelineActivity.css", import.meta.url), "utf8"));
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

    await command("Page.enable");
    await command("Runtime.enable");
    await command("Emulation.setDeviceMetricsOverride", { width: 1024, height: 760, deviceScaleFactor: 1, mobile: false });
    await command("Page.navigate", { url: pathToFileURL(page).href });
    assert.equal(await wait("!!document.querySelector('.timeline-activity-denials')"), true, "denial cards render in the folded live timeline");

    // 1. Folded live activity: both denied calls and full user replies are visible without opening any dialog.
    const liveFolded = await evaluate<{ cards: { label: string; feedback: string; height: number }[]; dialogOpen: boolean }>(`(() => ({
      dialogOpen: !!document.querySelector('dialog[open]'),
      cards: Array.from(document.querySelectorAll('.timeline-denial-card')).map(card => ({
        label: card.querySelector('.timeline-denial-label')?.textContent ?? '',
        feedback: card.querySelector('.timeline-denial-feedback')?.textContent ?? '',
        height: card.getBoundingClientRect().height,
      })),
    }))()`);
    assert.equal(liveFolded.dialogOpen, false);
    assert.equal(liveFolded.cards.length, 2, "normal npm test failure does not create a denial card");
    assert.equal(liveFolded.cards[0].label, "You denied shell_command outside the sandbox");
    assert.equal(liveFolded.cards[0].feedback, "you should already have access to api.github.com");
    assert.ok(liveFolded.cards[0].height > 20, "denial card is visibly laid out");
    assert.equal(liveFolded.cards[1].label, "You denied write_file");
    assert.equal(liveFolded.cards[1].feedback, "write the scratch output under tmp/ instead of editing src/app.ts");

    // 2. Once the turn finishes (still folded), the denial cards and replies stay visible.
    await evaluate("window.denialFixture.setRunning(false)");
    assert.equal(await wait("!document.querySelector('.timeline-activity-steps')"), true);
    const doneFoldedCount = await evaluate<number>("document.querySelectorAll('.timeline-denial-card .timeline-denial-feedback').length");
    assert.equal(doneFoldedCount, 2, "denial replies remain visible after the turn finishes");

    // 3. Clicking the denial header opens the ToolCallDialog for that denied call.
    await evaluate("document.querySelector('.timeline-denial-header').click()");
    assert.equal(await wait("!!document.querySelector('dialog.tool-call-dialog[open]')"), true, "clicking the denial card opens the tool dialog");
    const dialogError = await evaluate<string>("document.querySelector('dialog.tool-call-dialog[open] .tool-error')?.textContent ?? ''");
    assert.match(dialogError, /you should already have access to api\.github\.com/);
    await evaluate("document.querySelector('dialog.tool-call-dialog[open] .app-window-close')?.click()");
    assert.equal(await wait("!document.querySelector('dialog.tool-call-dialog[open]')"), true);

    // 4. Expanding the activity shows the full reply directly on each denied tool tile (not truncated, not duplicated).
    await evaluate("document.querySelector('.timeline-activity-line').click()");
    assert.equal(await wait("document.querySelector('.timeline-activity')?.getAttribute('data-expanded') === 'true'"), true);
    const expanded = await evaluate<{ foldedCards: number; replies: { text: string; height: number }[]; outcomes: string[] }>(`(() => ({
      foldedCards: document.querySelectorAll('.timeline-activity-denials').length,
      replies: Array.from(document.querySelectorAll('.tool-denial-reply-text')).map(el => ({
        text: el.textContent ?? '', height: el.getBoundingClientRect().height,
      })),
      outcomes: Array.from(document.querySelectorAll('.message-tool .tool-outcome')).map(el => el.textContent ?? ''),
    }))()`);
    assert.equal(expanded.foldedCards, 0, "folded denial strip hides once the activity is expanded");
    assert.deepEqual(expanded.replies.map(r => r.text), [
      "you should already have access to api.github.com",
      "write the scratch output under tmp/ instead of editing src/app.ts",
    ]);
    assert.ok(expanded.replies.every(r => r.height > 12));
    assert.ok(expanded.outcomes.includes("Denied outside the sandbox"));
    assert.ok(expanded.outcomes.includes("Denied"));
    assert.deepEqual(problems, []);
  } finally {
    if (socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify({ id: 9999, method: "Browser.close" }));
    socket?.close();
    browser?.kill();
    await rm(root, { recursive: true, force: true, maxRetries: 8, retryDelay: 100 });
  }
});
