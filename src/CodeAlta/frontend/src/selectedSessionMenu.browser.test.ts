import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import { build } from "esbuild";
import { browserBaseArgs, browserExecutable, endBrowser, waitForBrowserPort } from "./browserTarget";
import { devToolsAnswerLimit, pageWaitLimit, testLimit, testLimitRanOut } from "./testTime";

// Mount main.tsx itself, not a test-provided PluginButtonsContext around an extracted row: a hook in App cannot
// read the provider App returns. Both a project and Chats must use the row's identity without opening that session.
test("the selected-scope Explorer menu reads plugins below App's provider and acts for its row without selecting it", { skip: !browserExecutable, timeout: testLimit(90_000) }, async () => {
  const root = await mkdtemp(join(tmpdir(), "codealta-selected-session-menu-"));
  let browser: ReturnType<typeof spawn> | undefined, socket: WebSocket | undefined;
  try {
    await build({ entryPoints: [fileURLToPath(new URL("./main.tsx", import.meta.url))], outfile: join(root, "fixture.js"),
      bundle: true, platform: "browser", format: "iife", loader: { ".css": "empty", ".flf": "text", ".svg": "dataurl" },
      define: { "import.meta.env.VITE_DEMO_MODE": '"false"' }, plugins: [{ name: "isolated-selected-session-menu", setup(bundle) {
        bundle.onResolve({ filter: /^#neoastra$/ }, () => ({ path: fileURLToPath(new URL("./selectedSessionMenu.neoastra.mount.ts", import.meta.url)) }));
        bundle.onResolve({ filter: /^monaco-editor\/.*\?worker$/ }, args => ({ path: args.path, namespace: "fixture-worker" }));
        bundle.onLoad({ filter: /.*/, namespace: "fixture-worker" }, async () => {
          const worker = await build({ entryPoints: [fileURLToPath(new URL("../node_modules/monaco-editor/esm/vs/editor/editor.worker.js", import.meta.url))],
            bundle: true, platform: "browser", format: "iife", write: false });
          return { loader: "js", contents: `export default class extends Worker { constructor() {
            const url=URL.createObjectURL(new Blob([${JSON.stringify(worker.outputFiles[0].text)}],{type:"text/javascript"}));
            super(url); URL.revokeObjectURL(url);
          } }` };
        });
      } }] });
    await writeFile(join(root, "style.css"), (await Promise.all([
      "../node_modules/@blueprintjs/core/lib/css/blueprint.css", "../node_modules/flexlayout-react/style/light.css", "./style.css",
    ].map(path => readFile(new URL(path, import.meta.url), "utf8")))).join("\n"));
    const page = join(root, "fixture.html");
    await writeFile(page, '<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="style.css"></head><body><div id="root"></div><script src="fixture.js"></script></body></html>');
    browser = spawn(browserExecutable!, [...browserBaseArgs, "--allow-file-access-from-files",
      `--user-data-dir=${join(root, "profile")}`, "--remote-debugging-port=0", "about:blank"], { stdio: ["ignore", "ignore", "pipe"], windowsHide: true });
    const port = await waitForBrowserPort(join(root, "profile"), browser);
    const pages = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json() as { type: string; webSocketDebuggerUrl: string }[];
    socket = new WebSocket(pages.find(tab => tab.type === "page")!.webSocketDebuggerUrl);
    await new Promise<void>((resolve, reject) => { socket!.addEventListener("open", () => resolve(), { once: true }); socket!.addEventListener("error", reject, { once: true }); });
    const exceptions: string[] = [];
    socket.addEventListener("message", event => {
      const value = JSON.parse(String(event.data));
      if (value.method === "Runtime.exceptionThrown") exceptions.push(value.params.exceptionDetails.exception?.description ?? value.params.exceptionDetails.text);
      if (value.method === "Runtime.consoleAPICalled" && value.params.type === "error")
        exceptions.push(value.params.args.map((arg: { description?: string; value?: unknown }) => arg.description ?? arg.value).join(" "));
    });
    let sequence = 0;
    const command = (method: string, params: object = {}) => new Promise<Record<string, any>>((resolve, reject) => {
      const id = ++sequence;
      const reply = (event: MessageEvent) => {
        const value = JSON.parse(String(event.data));
        if (value.id !== id) return;
        socket!.removeEventListener("message", reply); clearTimeout(timer);
        value.error ? reject(new Error(JSON.stringify(value.error))) : resolve(value.result);
      };
      const timer = setTimeout(() => { socket!.removeEventListener("message", reply); reject(new Error(testLimitRanOut(devToolsAnswerLimit, `the answer to ${method}`))); }, devToolsAnswerLimit);
      socket!.addEventListener("message", reply); socket!.send(JSON.stringify({ id, method, params }));
    });
    const evaluate = async (expression: string) => {
      const value = await command("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
      assert.equal(value.exceptionDetails, undefined, JSON.stringify(value.exceptionDetails)); return value.result?.value;
    };
    const until = async (condition: string, what: string) => {
      const found = await evaluate(`new Promise(resolve=>{const end=Date.now()+${pageWaitLimit};const tick=()=>{if(${condition})resolve(true);else if(Date.now()>end)resolve(false);else setTimeout(tick,20)};tick()})`);
      assert.equal(found, true, `${what}; ${exceptions.join("\n")}; menu: ${await evaluate("document.querySelector('.session-tab-popup')?.textContent")}`);
    };
    const frames = () => evaluate("new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(()=>resolve(true))))");
    const key = async (key: string, virtual: number, text?: string) => {
      for (const type of ["keyDown", "keyUp"]) await command("Input.dispatchKeyEvent", { type, key, code: key, windowsVirtualKeyCode: virtual, ...(text ? { text } : {}) });
    };
    const row = (id: string) => `document.querySelector('.session-row[data-session-id="${id}"]')`;
    const trigger = (id: string) => `${row(id)}.querySelector('.session-actions-trigger')`;
    const entries = "[...document.querySelectorAll('.session-tab-popup [role=menuitem]')]";
    const selection = `({ scope: document.querySelector('button[data-scope][aria-pressed=true]')?.dataset.scope,
      session: document.querySelector('.session-row > button:first-child[aria-pressed=true]')?.parentElement.dataset.sessionId,
      tabs: [...document.querySelectorAll('.session-dock [data-session-node]')].map(node=>node.dataset.sessionNode) })`;
    const reads = "selectedMenuFixture.state.reads.filter(read=>read.place==='SessionMenu')";
    const openMenu = async (id: string) => {
      await evaluate(`${trigger(id)}.focus(); ${trigger(id)}.click()`);
      await until("!!document.querySelector('.session-tab-popup')", `the selected-scope menu of ${id}`);
    };
    // A session of a project can have its changes reviewed and move to another project; a chat has no project for either.
    const pluginLine = async (move = true) => {
      await until(`${entries}.some(item=>item.textContent.trim()==='Statistics of this session')`, "the plugin line under the production provider");
      // Each entry with the key of its row shortcut, shown at its end.
      assert.deepEqual(await evaluate(`${entries}.map(item=>[item.querySelector('.bp6-fill').textContent.trim(), item.querySelector('.bp6-menu-item-label')?.textContent ?? ''].filter(Boolean).join(' | '))`),
        ["Open session", "Rename… | CtrlShiftR", "Fork… | CtrlShiftB", "Attachments…", ...(move ? ["Review changes", "Move to project…"] : []), "Archive | CtrlShiftA", "Delete… | CtrlShiftD", "Open Board", "Statistics of this session"]);
      assert.equal(await evaluate("document.querySelectorAll('.session-tab-popup .bp6-menu-divider').length"), 2, "canvas and plugin groups keep their dividers");
    };
    const assertReads = async (projectId: string | null, sessionId: string) => {
      const actual = await evaluate(`${reads}.map(({ expectedEpoch, projectId, sessionId })=>({ expectedEpoch, projectId, sessionId }))`);
      assert.ok(actual.length > 0, "the row was read, not the default context");
      for (const read of actual) assert.deepEqual(read, { expectedEpoch: "12345678-1234-1234-1234-123456789abc", projectId, sessionId });
    };
    await command("Page.enable"); await command("Runtime.enable");
    await command("Emulation.setFocusEmulationEnabled", { enabled: true });
    await command("Emulation.setDeviceMetricsOverride", { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false });
    await command("Page.addScriptToEvaluateOnNewDocument", { source: "localStorage.setItem('settingsFixtureOwned','true')" });
    await command("Page.navigate", { url: pathToFileURL(page).href });
    await until(`!!${row("two")} && ${row("one")}.firstElementChild.getAttribute('aria-pressed')==='true'`, "the selected project with session one open");
    await until("selectedMenuFixture.state.reads.some(read=>read.place==='TitleBar')", "the production plugin provider is ready");
    assert.deepEqual(await evaluate(reads), [], "no session menu reads while closed");
    const projectSelection = await evaluate(selection);

    // The nonselected row in the selected project: the original regression, with the application's canvas lines intact.
    await openMenu("two"); await pluginLine(); await assertReads("project", "two");
    assert.deepEqual(await evaluate(selection), projectSelection, "opening the menu neither selects nor opens its session");
    await until("document.activeElement?.textContent.trim()==='Open session'", "the first menu entry has focus");
    await key("End", 35); await key("Enter", 13, "\r");
    await until("selectedMenuFixture.state.invoked.length===1 && !document.querySelector('.session-tab-popup')", "the plugin command ran and the menu closed");
    assert.deepEqual(await evaluate("selectedMenuFixture.state.invoked.map(({commandId,projectId,sessionId})=>({commandId,projectId,sessionId}))"),
      [{ commandId: "builtin:statistics/command/statistics-session", projectId: "project", sessionId: "two" }]);
    assert.deepEqual(await evaluate(selection), projectSelection, "running the plugin does not select or open its session either");
    assert.equal(await evaluate(`document.activeElement===${trigger("two")}`), true, "activation restores focus to the menu's row");

    // Late plugin lines grow the same menu without losing focus or running past the bottom of a short window.
    await command("Emulation.setDeviceMetricsOverride", { width: 1280, height: 320, deviceScaleFactor: 1, mobile: false });
    await evaluate("selectedMenuFixture.state.hold=true"); await openMenu("two");
    await until("selectedMenuFixture.state.pending.length>0", "the menu is waiting for plugins");
    await key("End", 35);
    await evaluate("selectedMenuFixture.release('Statistics of this session'); selectedMenuFixture.state.hold=false");
    await pluginLine(); await frames();
    assert.equal(await evaluate("document.activeElement?.textContent.trim()"), "Open Board", "loading plugins keeps the currently focused entry");
    assert.ok(await evaluate("document.querySelector('.session-tab-popup').getBoundingClientRect().bottom <= innerHeight"), "the enlarged menu stays inside the window");
    await key("Escape", 27);
    await until("!document.querySelector('.session-tab-popup')", "the resized menu closed");
    await command("Emulation.setDeviceMetricsOverride", { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false });

    // The selected row also works; Escape preserves the existing origin and lifetime behavior.
    await evaluate("selectedMenuFixture.state.reads.length=0");
    await openMenu("one"); await pluginLine(); await assertReads("project", "one");
    await key("Escape", 27);
    await until(`!document.querySelector('.session-tab-popup') && document.activeElement===${trigger("one")}`, "Escape returns to the same row");
    // A built-in action also acts on the right-clicked row, even when it has no tab.
    await evaluate("document.querySelector('#session-prompt').focus()");
    const targetPoint = await evaluate(`(() => { const r = ${row("two")}.firstElementChild.getBoundingClientRect(); return { x: r.left + 30, y: r.top + r.height / 2 }; })()`);
    for (const type of ["mousePressed", "mouseReleased"]) await command("Input.dispatchMouseEvent", { type, ...targetPoint, button: "right", clickCount: 1 });
    await until(`${entries}.some(item=>item.textContent.startsWith("Rename…"))`, "the row menu");
    await evaluate(`${entries}.find(item=>item.textContent.startsWith("Rename…")).click()`);
    await until("!!document.querySelector('.rename-form input')", "rename the unselected session");
    assert.equal(await evaluate("document.querySelector('.rename-form input').value"), await evaluate(`${row("two")}.firstElementChild.dataset.fullText`));
    assert.deepEqual(await evaluate(selection), projectSelection);
    await key("N", 78, "N");
    await key("Enter", 13, "\r");
    await until("settingsShellFixture.renameRequests.length === 1", "rename sent");
    assert.deepEqual(await evaluate("settingsShellFixture.renameRequests.map(r=>[r.sessionId,r.projectId,r.title])"), [["two", "project", "N"]]);
    await evaluate("settingsShellFixture.releaseExactRename()");
    await until(`${row("two")}.firstElementChild.dataset.fullText === "N" && !document.querySelector('.rename-popover')`, "rename confirmed");
    assert.deepEqual(await evaluate(selection), projectSelection);
    await until("!!document.activeElement?.closest('#session-prompt')", "the rename returns to the prompt");

    await openMenu("two");
    await evaluate(`${entries}.find(item=>item.textContent.startsWith("Fork…")).click()`);
    await until("!!document.querySelector('.branch-act:not(:disabled)')", "fork without a source tab");
    await evaluate("document.querySelector('.branch-act').click()");
    await until(`!!${row("forked")} && !document.querySelector('.session-branch-dialog')`, "fork created in background");
    assert.deepEqual(await evaluate("selectedMenuFixture.state.forks.map(r=>[r.sessionId,r.projectId,r.openAsChild])"), [["two", "project", false]]);
    assert.deepEqual(await evaluate(selection), projectSelection);
    // Checking Open as child nests the fork directly under its source row in the Explorer.
    await openMenu("two");
    await evaluate(`${entries}.find(item=>item.textContent.startsWith("Fork…")).click()`);
    await until("!!document.querySelector('.branch-open-as-child input') && !!document.querySelector('.branch-act:not(:disabled)')", "fork dialog with Open as child");
    await evaluate("document.querySelector('.branch-open-as-child input').click()");
    await until("document.querySelector('.branch-open-as-child input').checked === true", "Open as child checked");
    await evaluate("document.querySelector('.branch-act').click()");
    await until(`!!${row("forked-2")} && !document.querySelector('.session-branch-dialog')`, "child fork created and visible under its parent");
    assert.deepEqual(await evaluate("selectedMenuFixture.state.forks.map(r=>[r.sessionId,r.projectId,r.openAsChild])"), [["two", "project", false], ["two", "project", true]]);
    assert.equal(await evaluate(`parseFloat(getComputedStyle(${row("forked-2")}.firstElementChild).paddingLeft) > parseFloat(getComputedStyle(${row("two")}.firstElementChild).paddingLeft)`), true, "child fork is indented under its source");
    assert.equal(await evaluate(`${row("two")}.firstElementChild.getAttribute('aria-expanded')`), "true", "source row is expanded to show the child fork");
    await openMenu("forked");
    await evaluate(`${entries}.find(item=>item.textContent.startsWith("Remote Control")).click()`);
    await until("!!document.querySelector('[data-remote-control-on]')", "Remote Control beside the unopened row");
    await evaluate("document.querySelector('[data-remote-control-on]').click()");
    await until("selectedMenuFixture.state.remoteChanges.length === 1", "Remote Control sent");
    assert.deepEqual(await evaluate("selectedMenuFixture.state.remoteChanges.map(r=>[r.sessionId,r.enabled])"), [["forked", true]]);
    assert.deepEqual(await evaluate(selection), projectSelection);
    await key("Escape", 27);
    // A read retained by a closed menu cannot publish into the next selection or steal its keyboard focus.
    await evaluate("selectedMenuFixture.state.hold=true"); await openMenu("two");
    await until("selectedMenuFixture.state.pending.length>0", "the delayed row read");
    await evaluate(`${row("one")}.firstElementChild.focus(); ${row("one")}.firstElementChild.click()`);
    await until("!document.querySelector('.session-tab-popup') && selectedMenuFixture.state.pending.every(read=>read.signal.aborted)", "closing retires every row read");
    await evaluate("selectedMenuFixture.release(); selectedMenuFixture.state.hold=false"); await frames();
    assert.equal(await evaluate("document.querySelector('.session-tab-popup')"), null);
    assert.equal(await evaluate(`document.activeElement===${row("one")}.firstElementChild`), true);

    // A click of the mouse on a row gives the keyboard to the prompt (#307): the letters typed there are the prompt's,
    // and the key that archives, shown in the menu, archives the selected session from there (#322).
    const box = await evaluate(`(() => { const box = ${row("one")}.firstElementChild.getBoundingClientRect(); return { x: box.left + 30, y: box.top + box.height / 2 }; })()`);
    assert.equal(await evaluate(`document.elementFromPoint(${box.x}, ${box.y})?.closest('.session-row')?.dataset.sessionId`), "one", "the row is under the pointer");
    for (const type of ["mousePressed", "mouseReleased"]) await command("Input.dispatchMouseEvent", { type, x: box.x, y: box.y, button: "left", clickCount: 1 });
    await until("!!document.activeElement?.closest('#session-prompt')", "the click gives the keyboard to the prompt of the session");
    for (const [letter, selector] of [["R", ".rename-form input"], ["D", ".confirm-subject"]]) {
      await until("!!document.activeElement?.closest('#session-prompt')", "the prompt has keyboard focus");
      for (const type of ["keyDown", "keyUp"]) await command("Input.dispatchKeyEvent", { type, key: letter, code: `Key${letter}`, windowsVirtualKeyCode: letter.charCodeAt(0), modifiers: 2 | 8 });
      await until(`!!document.querySelector('${selector}')`, `Ctrl+Shift+${letter} from the prompt`);
      assert.equal(await evaluate(`document.querySelector('${selector}').value ?? document.querySelector('${selector}').textContent`), await evaluate(`${row("one")}.firstElementChild.dataset.fullText`));
      await key("Escape", 27);
      await until("!document.querySelector('.rename-popover')", "the question closed");
    }
    await evaluate("document.querySelector('#session-prompt').focus()");
    await key("a", 97, "a"); await key("f", 102, "f"); await frames();
    assert.equal(await evaluate("!!document.activeElement?.closest('#session-prompt')"), true, "the letters stay in the prompt");
    assert.equal(await evaluate("settingsShellFixture.sessionArchives.length"), 0, "a letter alone archives nothing");
    for (const type of ["keyDown", "keyUp"]) await command("Input.dispatchKeyEvent", { type, key: "A", code: "KeyA", windowsVirtualKeyCode: 65, modifiers: 2 | 8 });
    await until("settingsShellFixture.sessionArchives.length===1", "Ctrl+Shift+A in the prompt archives the selected session");
    assert.deepEqual(await evaluate("settingsShellFixture.sessionArchives.map(({ sessionId, withChildren }) => ({ sessionId, withChildren }))"), [{ sessionId: "one", withChildren: false }]);

    // The remote Delete entry has no key hint, and Delete/Backspace on a focused remote row cannot open its question.
    await openMenu("remote");
    const deleteEntry = `${entries}.find(item=>item.querySelector('.bp6-fill')?.textContent.trim()==='Delete…')`;
    assert.equal(await evaluate(`!!${deleteEntry} && !${deleteEntry}.matches('[aria-disabled=true], .bp6-disabled') && !${deleteEntry}.querySelector('.bp6-menu-item-label')`), true);
    await key("Escape", 27);
    await until("!document.querySelector('.session-tab-popup')", "the remote row menu closed");
    await evaluate(`${row("remote")}.firstElementChild.focus()`);
    await key("Delete", 46); await key("Backspace", 8); await frames();
    assert.equal(await evaluate("!!document.querySelector('.confirm-form')"), false);
    assert.equal(await evaluate(`document.activeElement===${row("remote")}.firstElementChild`), true);

    const beforeRemoteDelete = await evaluate(selection);
    await openMenu("remote");
    await evaluate(`${deleteEntry}.click()`);
    await until("document.querySelector('.confirm-subject')?.textContent==='Remote work'", "the remote title is shown in the question");
    assert.deepEqual(await evaluate(selection), beforeRemoteDelete);
    // Tell the fixture's shell to publish a new list, as the real shell does when a machine changes its sessions.
    await evaluate("localStorage.setItem('remoteFixtureTitle','Renamed elsewhere'); projectFocusFixture.notify({kind:'sessions-changed'})");
    await until(`${row("remote")}.querySelector('[data-full-text]').dataset.fullText==='Renamed elsewhere'`, "the Explorer receives the new title");
    assert.equal(await evaluate("document.querySelector('.confirm-subject').textContent"), "Remote work", "the open question does not confirm the changed title");
    await evaluate("[...document.querySelectorAll('.confirm-form button')].find(button=>button.textContent==='Delete').click()");
    await until("selectedMenuFixture.state.remoteDeletes.length===1 && !!document.querySelector('.confirm-error')", "the node rejects the old title");
    assert.deepEqual(await evaluate("selectedMenuFixture.state.remoteDeletes.map(({sessionId, machineId, confirmedTitle})=>({sessionId, machineId, confirmedTitle}))"),
      [{ sessionId: "remote", machineId: "test-machine", confirmedTitle: "Remote work" }]);
    await key("Escape", 27);
    await until("!document.querySelector('.confirm-form')", "the rejected question closes");

    // Keep the project session: deleting it later must remove just this background tab.
    await evaluate(`${row("one")}.firstElementChild.dispatchEvent(new MouseEvent("dblclick", {bubbles:true}))`);
    const keptTab = await evaluate("document.querySelector('.session-dock [data-session-node]:not([data-transient])')?.dataset.sessionNode");
    assert.ok(keptTab);
    // Chats is now the selected scope, not ExplorerSessions' off-scope list. Its nonselected row has no project context.
    await evaluate("document.querySelector('.project-root-list button[data-scope=\"\"]').click()");
    await until(`!!${row("chat-1")}`, "Chats is the selected scope");
    await evaluate(`${row("chat-1")}.firstElementChild.click()`);
    await until(`${row("chat-1")}.firstElementChild.getAttribute('aria-pressed')==='true'`, "the first chat is selected");
    const chatSelection = await evaluate(selection);
    await evaluate(`selectedMenuFixture.state.reads.length=0; ${row("chat-2")}.dispatchEvent(new MouseEvent('contextmenu',{bubbles:true,cancelable:true}))`);
    await pluginLine(false); await assertReads(null, "chat-2");
    assert.deepEqual(await evaluate(selection), chatSelection);
    await evaluate(`${entries}.at(-1).click()`);
    await until("selectedMenuFixture.state.invoked.length===2 && !document.querySelector('.session-tab-popup')", "the chat's plugin command ran");
    assert.deepEqual(await evaluate("selectedMenuFixture.state.invoked[1].projectId"), null);
    assert.equal(await evaluate("selectedMenuFixture.state.invoked[1].sessionId"), "chat-2");
    assert.deepEqual(await evaluate(selection), chatSelection);
    assert.equal(await evaluate("settingsShellFixture.deleteRequests.length+settingsShellFixture.creates.length"), 0);

    // The built-in action still runs before App clears its captured menu target.
    await openMenu("chat-2");
    await evaluate(`${entries}.find(item=>item.textContent.trim()==='Open session').click()`);
    await until(`${row("chat-2")}.firstElementChild.getAttribute('aria-pressed')==='true' && !document.querySelector('.session-tab-popup')`, "Open session keeps its original action");
    assert.equal(await evaluate("selectedMenuFixture.state.invoked.length"), 2);

    // The target belongs to another expanded scope, with a background tab.
    const projectButton = 'document.querySelector(\'button[data-scope="project"]\')';
    await evaluate(`if (${projectButton}.getAttribute('aria-expanded') !== 'true') ${projectButton}.querySelector('.tree-twist').click()`);
    const otherRow = 'document.querySelector(\'#project-list .session-row[data-family-id="one"]\')';
    await until(`!!${otherRow}`, "the project row outside Chats");
    const beforeDelete = await evaluate(selection);
    await evaluate(`${otherRow}.dispatchEvent(new MouseEvent("contextmenu", {bubbles:true,cancelable:true}))`);
    await until(`!!${deleteEntry}`, "delete entry in the other scope");
    await evaluate(`${deleteEntry}.click()`);
    await until("document.querySelector('.confirm-subject')?.textContent === 'one'", "delete the project session, not the chat");
    await evaluate("document.querySelector('.confirm-form button.bp6-intent-danger').click()");
    await until("settingsShellFixture.deleteRequests.length === 1", "delete sent");
    assert.deepEqual(await evaluate("settingsShellFixture.deleteRequests.map(r=>[r.sessionId,r.projectId,r.confirmedTitle])"), [["one","project","one"]]);
    await evaluate("settingsShellFixture.catalog.sessions.splice(settingsShellFixture.catalog.sessions.findIndex(row=>row.id === 'one'),1); settingsShellFixture.releaseExactDelete()");
    await until(`!${otherRow} && !document.querySelector('.confirm-form')`, "only the deleted session disappeared");
    assert.deepEqual(await evaluate(selection), { ...beforeDelete, tabs: beforeDelete.tabs.filter((id: string) => id !== keptTab) });
    assert.deepEqual(exceptions, []);
  } finally {
    socket?.close();
    await endBrowser(browser);
    await rm(root, { recursive: true, force: true, maxRetries: 8, retryDelay: 100 });
  }
});
