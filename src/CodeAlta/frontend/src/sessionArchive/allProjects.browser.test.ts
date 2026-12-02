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

test("every project of the space shows its sessions with their project, checked, archived and deleted across projects as in one",
  { skip: !browserExecutable, timeout: testLimit(180_000) }, async () => {
  const root = await mkdtemp(join(tmpdir(), "codealta-all-projects-"));
  let browser: ReturnType<typeof spawn> | undefined;
  let socket: WebSocket | undefined;
  try {
    await build({ entryPoints: [fileURLToPath(new URL("./allProjects.mount.tsx", import.meta.url))], outfile: join(root, "fixture.js"), bundle: true, platform: "browser", format: "iife" });
    await writeFile(join(root, "style.css"), await readFile(new URL("../../node_modules/@blueprintjs/core/lib/css/blueprint.css", import.meta.url), "utf8")
      + await readFile(new URL("../../node_modules/@blueprintjs/table/lib/css/table.css", import.meta.url), "utf8")
      + await readFile(new URL("../style.css", import.meta.url), "utf8"));
    const page = join(root, "fixture.html");
    await writeFile(page, '<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="style.css"></head><body class="bp6-dark"><div id="root"></div><script src="fixture.js"></script></body></html>');
    browser = spawn(browserExecutable!, [...browserBaseArgs, "--window-size=1200,900",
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
    const dialog = "document.querySelector('dialog.session-browser[open]')";
    const titles = `[...${dialog}.querySelectorAll('.session-browser-name')].map(cell=>cell.textContent)`;
    const places = `[...${dialog}.querySelectorAll('.bp6-table-cell.session-browser-project')].map(cell=>cell.textContent)`;
    const footerButton = (text: string) => `[...${dialog}.querySelectorAll('.session-browser-footer button')].find(button=>button.textContent===${JSON.stringify(text)})`;
    const confirm = "document.querySelector('.confirm-form')";
    const state = <T,>(name: string) => evaluate<T>(`allProjectsFixture.state.${name}`);
    const box = (title: string) => `${dialog}.querySelector('input[aria-label="Select ${title}"]')`;
    const all = `${dialog}.querySelector('input[aria-label="Select every session shown"]')`;
    const checkedTitles = `[...${dialog}.querySelectorAll('.session-browser-results input[aria-label^="Select "]:not([aria-label="Select every session shown"])')].filter(input=>input.checked).map(input=>input.getAttribute('aria-label').slice(7))`;
    const status = `${dialog}.querySelector('.checked-footer [role=status]')?.textContent`;
    const scope = (value: string) => evaluate(`(()=>{const select=${dialog}.querySelector('select[aria-label="Session browser scope"]');select.value=${JSON.stringify(value)};select.dispatchEvent(new Event('change',{bubbles:true}))})()`);
    const type = (text: string) => evaluate(`(()=>{const input=${dialog}.querySelector('input[type=search]');const set=Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set;set.call(input,${JSON.stringify(text)});input.dispatchEvent(new Event('input',{bubbles:true}))})()`);
    const lastWant = () => evaluate<(string | number | null)[]>("allProjectsFixture.state.wants.at(-1)");
    await command("Page.navigate", { url: pathToFileURL(page).href });
    assert.equal(await wait("window.allProjectsFixture"), true);

    // Opened from the Parser project: its sessions only, without a column of the project.
    await evaluate("allProjectsFixture.show()");
    assert.equal(await wait(`${dialog} && ${titles}.length===5`), true);
    assert.deepEqual(await evaluate(titles), ["Write the tests", "Review the parser", "Check the lexer", "Plan the release", "Remote build"]);
    assert.equal(await evaluate(`!!${dialog}.querySelector('button[data-column="project"]')`), false);
    assert.deepEqual(await lastWant(), ["p1", "", 200]);

    // Every project: the sessions of each project and the chats as one tree, each with where it is. A child in another
    // project is under the session it comes from; archived-project and paired-machine rows cannot be checked.
    await scope("all");
    assert.equal(await wait(`${titles}.length===9`), true);
    assert.equal(await evaluate(`document.getElementById('session-browser-title').textContent`), "Sessions · All projects");
    assert.deepEqual(await evaluate(titles), ["Write the tests", "Write the guide", "Review the parser", "Check the lexer", "Plan the release", "Release notes", "Ask about tokens", "Legacy cleanup", "Remote build"]);
    assert.deepEqual(await evaluate(places), ["Parser", "Docs", "Parser", "Parser", "Parser", "Docs", "Chats", "Legacy (archived, read-only)", "Parser"]);
    assert.equal(await evaluate(`${box("Legacy cleanup")}.disabled && ${box("Remote build")}.disabled && !${box("Release notes")}.disabled`), true);
    assert.match(await evaluate<string>(`${dialog}.querySelector('.session-browser-toolbar [role=status]').textContent`), /^9 of 9 sessions/);
    // Show more counts the older rows of every project and of the chats.
    assert.equal(await evaluate(`${dialog}.querySelector('.session-browser-more').textContent`), "Show more… (4)");
    assert.deepEqual(await lastWant(), ["all", "", 200]);
    assert.equal(await evaluate(`[...${dialog}.querySelectorAll('.app-window-body, .session-browser-results, .session-browser-footer, .session-browser-toolbar')].every(part=>part.scrollWidth<=part.clientWidth+1)`), true);

    // Plan is checked with its child in the Docs project: both are deleted, the child first, nothing kept.
    await evaluate(`${box("Plan the release")}.click()`);
    assert.equal(await wait(`${status}==='2 selected'`), true);
    assert.deepEqual(await evaluate(checkedTitles), ["Plan the release", "Release notes"]);
    await evaluate(`${footerButton("Delete 2…")}.click()`);
    assert.equal(await wait(`${confirm}?.textContent.includes('Delete 2 sessions?')`), true);
    assert.doesNotMatch(await evaluate<string>(`${confirm}.textContent`), /you did not select/);
    await evaluate(`[...${confirm}.querySelectorAll('button')].find(button=>button.textContent==='Delete').click()`);
    assert.equal(await wait(`!${confirm} && !${status}`), true);
    assert.deepEqual(await state("removed"), [["notes", "plan"]]);

    // A Shift-click checks the rows of several projects at once, and Archive archives them together.
    await evaluate(`${box("Write the tests")}.click()`);
    await evaluate(`${box("Review the parser")}.dispatchEvent(new MouseEvent('click',{bubbles:true,shiftKey:true}))`);
    assert.equal(await wait(`${status}==='4 selected'`), true);
    await evaluate(`${footerButton("Archive 4")}.click()`);
    assert.equal(await wait(`!${status}`), true);
    assert.deepEqual(await state("archived"), [["tests", "guide", "review", "check"]]);

    // The column of the project sorts the trees by where they are.
    await evaluate(`${dialog}.querySelector('button[data-column="project"]').click()`);
    assert.equal(await wait(`${titles}[0]==='Ask about tokens'`), true);
    assert.deepEqual(await evaluate(titles), ["Ask about tokens", "Write the guide", "Legacy cleanup", "Write the tests", "Review the parser", "Check the lexer", "Plan the release", "Release notes", "Remote build"]);

    // A search (including label: filter) finds the sessions of every project, and asks the host to look in all of them.
    await type("label:audit");
    assert.equal(await wait(`${titles}.length===2`), true);
    assert.deepEqual(await evaluate(places), ["Docs", "Parser"]);
    await type("release");
    assert.equal(await wait(`${titles}.length===2`), true);
    assert.deepEqual(await evaluate(places), ["Parser", "Docs"]);
    assert.equal(await evaluate(`!${dialog}.querySelector('.session-browser-more')`), true);
    assert.deepEqual(await lastWant(), ["all", "release", 200]);
    await type("");
    assert.equal(await wait(`${titles}.length===9`), true);

    // Show more asks for more rows of every project and receives the older row.
    await evaluate(`${dialog}.querySelector('.session-browser-more').click()`);
    assert.equal(await wait(`allProjectsFixture.state.wants.at(-1)[2]===400 && ${titles}.length===10`), true);
    assert.deepEqual(await lastWant(), ["all", "", 400]);

    // When the wire budget is reached (wantedTruncated), the browser tells the user older sessions remain unlisted.
    await evaluate(`allProjectsFixture.setTruncated(true)`);
    assert.equal(await wait(`!!${dialog}.querySelector('.session-browser-omitted')`), true);
    assert.match(await evaluate<string>(`${dialog}.querySelector('.session-browser-omitted').textContent`), /Older sessions not listed: 3/);
    await evaluate(`allProjectsFixture.setTruncated(false)`);

    // Under Archived, the archived sessions of every project, still in the order of their project; archived-project rows
    // cannot be checked, restored, or deleted, while Info stays enabled.
    await evaluate(`${dialog}.querySelector('.session-browser-archived').click()`);
    assert.equal(await wait(`${titles}.length===3`), true);
    assert.deepEqual(await evaluate(titles), ["Old outline", "Old legacy", "Old spike"]);
    assert.deepEqual(await evaluate(places), ["Docs", "Legacy (archived, read-only)", "Parser"]);
    assert.equal(await evaluate(`${box("Old legacy")}.disabled`), true);
    // Double-clicking the archived-project row must NOT call restore.
    await evaluate(`[...${dialog}.querySelectorAll('.session-browser-cell')].find(cell => cell.textContent.includes('Old legacy')).dispatchEvent(new MouseEvent('dblclick', { bubbles: true }))`);
    assert.deepEqual(await state("singleRestored"), []);
    // Selecting Old legacy (ArrowDown from row 0) disables Restore and Delete, while Info stays enabled.
    await evaluate(`${dialog}.querySelector('input[type=search]').focus()`);
    await command("Input.dispatchKeyEvent", { type: "rawKeyDown", key: "ArrowDown", code: "ArrowDown", windowsVirtualKeyCode: 40 });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "ArrowDown", code: "ArrowDown", windowsVirtualKeyCode: 40 });
    assert.equal(await wait(`${footerButton("Restore")}?.disabled === true && ${footerButton("Delete…")}?.disabled === true && ${footerButton("Info…")}?.disabled === false`), true);
    await evaluate(`${footerButton("Info…")}.click()`);
    assert.deepEqual(await state("singleInfo"), ["old-legacy"]);
    await evaluate(`${all}.click()`);
    assert.equal(await wait(`${status}==='2 selected'`), true);
    await evaluate(`${footerButton("Restore 2")}.click()`);
    assert.equal(await wait(`!${status}`), true);
    assert.deepEqual(await state("restored"), [["old", "old-docs"]]);

    // Back in the project: no column of the project, and the order it gave is gone with it.
    await evaluate(`${dialog}.querySelector('.session-browser-archived').click()`);
    await scope("project");
    assert.equal(await wait(`${titles}.length===5`), true);
    assert.deepEqual(await evaluate(titles), ["Write the tests", "Review the parser", "Check the lexer", "Plan the release", "Remote build"]);
    assert.equal(await evaluate(`!${dialog}.querySelector('button[data-column="project"]') && document.getElementById('session-browser-title').textContent==='Sessions · Parser'`), true);
  } finally {
    socket?.close();
    await endBrowser(browser);
    await rm(root, { recursive: true, force: true, maxRetries: 8, retryDelay: 100 });
  }
});
