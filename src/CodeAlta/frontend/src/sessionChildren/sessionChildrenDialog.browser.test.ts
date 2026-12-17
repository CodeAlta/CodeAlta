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

test("the child sessions of a session show their tree across projects, chats and spaces, and are deleted with it only once asked",
  { skip: !browserExecutable, timeout: testLimit(180_000) }, async () => {
  const root = await mkdtemp(join(tmpdir(), "codealta-session-children-"));
  let browser: ReturnType<typeof spawn> | undefined;
  let socket: WebSocket | undefined;
  try {
    await build({ entryPoints: [fileURLToPath(new URL("./sessionChildrenDialog.mount.tsx", import.meta.url))], outfile: join(root, "fixture.js"), bundle: true, platform: "browser", format: "iife" });
    await writeFile(join(root, "style.css"), await readFile(new URL("../../node_modules/@blueprintjs/core/lib/css/blueprint.css", import.meta.url), "utf8")
      + await readFile(new URL("../style.css", import.meta.url), "utf8") + await readFile(new URL("./sessionChildren.css", import.meta.url), "utf8"));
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
    const dialog = "document.querySelector('dialog.session-children-dialog[open]')";
    const rows = `[...${dialog}.querySelectorAll('.session-children-row')]`;
    const deleteButton = `[...${dialog}.querySelectorAll('.session-children-delete button')].find(button=>button.textContent.includes('Delete with all'))`;
    const confirm = "document.querySelector('.confirm-form')";
    const state = <T,>(name: string) => evaluate<T>(`childrenFixture.state.${name}`);
    await command("Page.navigate", { url: pathToFileURL(page).href });
    assert.equal(await wait("window.childrenFixture"), true);

    // Opened by Delete: the window says what Delete does, and shows the whole tree under the session.
    await evaluate("childrenFixture.show(true)");
    assert.equal(await wait(`${dialog} && ${rows}.length===4`), true);
    assert.match(await evaluate<string>(`${dialog}.querySelector('.session-children-note').textContent`), /Delete removes this session only, and not while it has child sessions/);
    assert.equal(await evaluate(`${dialog}.querySelector('h2').textContent.trim()`), "Child sessions of Plan the release");
    assert.match(await evaluate<string>(`${dialog}.querySelector('.reference-status').textContent`), /2 direct · 3 in all/);
    // Each row says where its session is: its project or the chats, and its space; it is indented under its parent.
    assert.deepEqual(await evaluate(`${rows}.map(row=>[row.querySelector('.session-children-title').textContent, row.querySelector('.session-children-scope').textContent,
      row.querySelector('.session-children-space').textContent, parseFloat(row.style.paddingInlineStart)].join('|'))`),
      ["Plan the release|Chat|Work|10", "Review the parser|Parser|Personal|28", "Write the tests|Chat|Personal|46", "Summarize|Chat|Work|28"]);
    assert.equal(await evaluate(`${rows}[2].getAttribute('aria-label')`), "Write the tests, child of Review the parser");
    assert.equal(await evaluate(`[...${dialog}.querySelectorAll('.app-window-body, .session-children-list')].every(part=>part.scrollWidth<=part.clientWidth+1)`), true);

    // Delete with all of them is asked about on its own, Cancel first; the answer names the sessions the user saw.
    assert.equal(await evaluate(`${deleteButton}.disabled`), false);
    await evaluate(`${deleteButton}.click()`);
    assert.equal(await wait(confirm), true);
    assert.match(await evaluate<string>(`${confirm}.textContent`), /Delete 4 sessions\?.*Plan the release.*the 3 sessions below it are deleted with their history\. Projects and their files are kept\./s);
    // The worktree the sessions work in is kept, unless the question is told to remove it; there is no Do not ask again.
    assert.match(await evaluate<string>(`${confirm}.textContent`), /These sessions work in the worktree quiet-heron, in \/trees\/parser\/quiet-heron\. It is kept, with its branch\./);
    assert.deepEqual(await evaluate(`[...${confirm}.querySelectorAll('label')].filter(label=>label.querySelector('input[type=checkbox]')).map(label=>label.textContent.trim())`), ["Also remove the worktree"]);
    assert.equal(await wait(`document.activeElement?.textContent==='Cancel'`), true);
    await evaluate("childrenFixture.answer('descendants_changed')");
    const reads = await state<number>("reads");
    await evaluate(`[...${confirm}.querySelectorAll('button')].find(button=>button.textContent==='Delete all').click()`);
    assert.equal(await wait(`${dialog}.querySelector('.session-children-status').textContent.includes('The child sessions changed')`), true);
    assert.deepEqual(await state("deletes"), [["child", "grandchild", "second"]]);
    assert.deepEqual(await state("worktrees"), [[]], "Not asked to: no worktree is removed.");
    assert.equal(await wait(`childrenFixture.state.reads>${reads}`), true, "The tree is read again.");
    assert.equal(await evaluate(`!!${confirm}`), false);

    await evaluate("childrenFixture.answer(null)");
    await evaluate(`${deleteButton}.click()`);
    assert.equal(await wait(confirm), true);
    assert.equal(await evaluate(`${confirm}.querySelector('input[type=checkbox]').checked`), false, "The question starts without removing the worktrees.");
    await evaluate(`${confirm}.querySelector('input[type=checkbox]').click()`);
    assert.equal(await wait(`${confirm}.textContent.includes('A worktree that holds changes that are not committed is kept')`), true);
    await evaluate(`[...${confirm}.querySelectorAll('button')].find(button=>button.textContent==='Delete all').click()`);
    assert.equal(await wait(`!${dialog}`), true, "The window closes once everything is deleted.");
    assert.equal(await state("closed"), 1);
    assert.deepEqual(await state("worktrees"), [[], ["/trees/parser/quiet-heron"]]);
    // Each question asks the host who works in the worktrees, naming every session the deletion deletes.
    assert.deepEqual(await state("checked"), [["parent", "child", "grandchild", "second"], ["parent", "child", "grandchild", "second"]]);

    // A session outside the tree works in the same worktree: it stays, and its removal is not offered.
    await evaluate("childrenFixture.show(true, false, true)");
    assert.equal(await wait(`${dialog} && ${rows}.length===4`), true);
    await evaluate(`${deleteButton}.click()`);
    assert.equal(await wait(confirm), true);
    assert.match(await evaluate<string>(`${confirm}.textContent`), /It is kept, with its branch\. Other sessions work in this worktree: it stays\./);
    assert.equal(await evaluate(`${confirm}.querySelector('input[type=checkbox]')`), null);
    await evaluate(`[...${confirm}.querySelectorAll('button')].find(button=>button.textContent==='Cancel').click()`);
    assert.equal(await wait(`!${confirm}`), true);

    // A session only the host knows of works in it: the question says so before anything is deleted, and stops offering it.
    await evaluate("childrenFixture.show(true, false, false, true)");
    assert.equal(await wait(`${dialog} && ${rows}.length===4`), true);
    await evaluate(`${deleteButton}.click()`);
    assert.equal(await wait(`${confirm}?.textContent.includes('Checking which sessions still work in them')`), true);
    assert.equal(await evaluate(`${confirm}.querySelector('input[type=checkbox]').disabled`), true, "Nothing is offered while the host checks.");
    assert.equal(await wait(`${confirm}.textContent.includes('Other sessions work in this worktree: it stays.')`), true);
    assert.equal(await evaluate(`${confirm}.querySelector('input[type=checkbox]')`), null);
    await evaluate(`[...${confirm}.querySelectorAll('button')].find(button=>button.textContent==='Cancel').click()`);
    assert.equal(await wait(`!${confirm}`), true);

    // A session at work keeps the tree: the window says which, offers to stop sub-agents, and unlocks deletion once stopped.
    await evaluate("childrenFixture.show(false, true, false, false, true)");
    assert.equal(await wait(`${dialog}?.querySelector('.session-children-stop button:not(:disabled)')`), true);
    await evaluate(`${dialog}.querySelector('.session-children-stop button').click()`);
    assert.equal(await wait(`${confirm}?.querySelector('input[type=checkbox]')?.checked`), true);
    await evaluate("childrenFixture.finish()");
    assert.equal(await wait(`!${confirm} && !${dialog}.querySelector('.session-children-stop')`), true);
    assert.deepEqual(await state("stops"), []);

    await evaluate("childrenFixture.show(false, true, false, false, false)");
    assert.equal(await wait(`${dialog} && ${rows}.length===4`), true);
    assert.match(await evaluate<string>(`${dialog}.querySelector('.session-children-note').textContent`), /Delete removes one session only/);
    assert.equal(await evaluate(`${rows}.filter(row=>row.querySelector('.session-children-work')).map(row=>row.querySelector('.session-children-title').textContent).join()`), "Write the tests");
    assert.equal(await evaluate(`${deleteButton}.disabled`), true);
    assert.equal(await evaluate(`${dialog}.querySelector('.session-children-status').textContent`), "Wait for the sessions at work to finish.");
    const stopButton = `[...${dialog}.querySelectorAll('.session-children-stop button')].find(button=>button.textContent.includes('Stop'))`;
    assert.equal(await evaluate(`!!${stopButton}`), true, "Stop sub-agent button is shown while a child is at work.");
    await evaluate(`${stopButton}.click()`);
    assert.equal(await wait(confirm), true);
    assert.match(await evaluate<string>(`${confirm}.textContent`), /Stop 1 sub-agent\?/);
    assert.equal(await evaluate(`${confirm}.querySelector('input[type=checkbox]')`), null, "Idle root has no 'Also stop this session' checkbox.");
    const readsBeforeStop = await state<number>("reads");
    await evaluate(`[...${confirm}.querySelectorAll('button')].find(button=>button.textContent==='Stop').click()`);
    assert.equal(await wait(`childrenFixture.state.reads>${readsBeforeStop} && !${confirm}`), true);
    assert.deepEqual(await state("stops"), [false]);
    assert.equal(await evaluate(`${deleteButton}.disabled`), false, "Stopping the active child unlocks tree deletion.");
    // A row opens its session, wherever it is.
    await evaluate(`${rows}[1].click()`);
    assert.equal(await wait(`!${dialog}`), true);
    assert.deepEqual(await state("opened"), ["child"]);
  } finally {
    socket?.close();
    await endBrowser(browser);
    await rm(root, { recursive: true, force: true, maxRetries: 8, retryDelay: 100 });
  }
});
