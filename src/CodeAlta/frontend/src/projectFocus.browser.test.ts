import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { readFileSync } from "node:fs";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import { build } from "esbuild";
import { browserBaseArgs, browserExecutable, endBrowser, waitForBrowserPort } from "./browserTarget";
import { devToolsAnswerLimit, pageWaitLimit, testLimit, testLimitRanOut } from "./testTime";

const edge = browserExecutable;
const appRender = "project-focus-app-render";
test("the Explorer keeps what is open; closing the window asks first; Ctrl+O focuses the opened project's prompt and cancellation restores its origin", { skip: !edge, timeout: testLimit(60_000) }, async t => {
  const root = await mkdtemp(join(tmpdir(), "codealta-project-focus-"));
  let browser: ReturnType<typeof spawn> | undefined;
  let socket: WebSocket | undefined;
  try {
    await build({ entryPoints: [fileURLToPath(new URL("./main.tsx", import.meta.url))], outfile: join(root, "fixture.js"),
      bundle: true, platform: "browser", format: "iife", loader: { ".css": "empty", ".flf": "text", ".svg": "dataurl" },
      define: { "import.meta.env.VITE_DEMO_MODE": '"false"' }, plugins: [{ name: "isolated-project-focus", setup(bundle) {
        bundle.onResolve({ filter: /^#neoastra$/ }, () => ({ path: fileURLToPath(new URL("./projectFocus.neoastra.mount.ts", import.meta.url)) }));
        bundle.onLoad({ filter: /[/\\]src[/\\]main\.tsx$/ }, async ({ path }) => {
          const source = await readFile(path, "utf8");
          const app = /^function App\(.*\) \{$/m;
          assert.match(source, app);
          // Count committed renders of App itself, not its children or StrictMode's extra render attempts.
          return { loader: "tsx", contents: source.replace(app, `$&\n  useLayoutEffect(() => { performance.mark("${appRender}"); });`) };
        });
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
    await writeFile(join(root, "style.css"), readFileSync(new URL("../node_modules/flexlayout-react/style/light.css", import.meta.url), "utf8") + readFileSync(new URL("./style.css", import.meta.url), "utf8"));
    const page = join(root, "fixture.html");
    await writeFile(page, '<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="style.css"></head><body><div id="root"></div><script src="fixture.js"></script></body></html>');
    browser = spawn(edge!, [...browserBaseArgs, "--allow-file-access-from-files",
      `--user-data-dir=${join(root, "profile")}`, "--remote-debugging-port=0", "about:blank"], { stdio: ["ignore", "ignore", "pipe"], windowsHide: true });
    const port = await waitForBrowserPort(join(root, "profile"), browser);
    const pages = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json() as { type?: string; webSocketDebuggerUrl?: string }[];
    const tab = pages.find(tab => tab.type === "page");
    assert.ok(tab?.webSocketDebuggerUrl);
    socket = new WebSocket(tab.webSocketDebuggerUrl);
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
      assert.equal(value.exceptionDetails, undefined); return value.result?.value;
    };
    const wait = (condition: string) => evaluate(`new Promise(resolve=>{const end=Date.now()+${pageWaitLimit};const tick=()=>{if(${condition})resolve(true);else if(Date.now()>end)resolve({focus:document.activeElement?.outerHTML.slice(0,300),promptText:document.querySelector('#catalog-prompt .view-lines')?.textContent,project:document.querySelector('.welcome-subtitle')?.textContent,errors:window.projectFocusErrors});else setTimeout(tick,20)};tick()})`);
    const frames = () => evaluate("new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(()=>requestAnimationFrame(()=>resolve(true)))))");
    const resetAppRenders = () => evaluate(`performance.clearMarks("${appRender}")`);
    const appRenders = () => evaluate(`performance.getEntriesByName("${appRender}", "mark").length`);
    const keystrokeRenders = async (text: string) => {
      await frames();
      const renders: number[] = [];
      for (const character of text) {
        await resetAppRenders();
        await command("Input.insertText", { text: character });
        await frames();
        renders.push(await appRenders());
      }
      return renders;
    };
    const key = async (key: string, code: string, virtual: number, ctrl = false) => {
      for (const type of ["keyDown", "keyUp"]) await command("Input.dispatchKeyEvent", { type, key, code, windowsVirtualKeyCode: virtual, modifiers: ctrl ? 2 : 0 });
    };
    const open = async () => {
      await key("o", "KeyO", 79, true);
      assert.equal(await wait("document.activeElement?.id==='saved-project-filter'"), true);
    };
    const filter = (text: string) => evaluate(`(()=>{const input=document.querySelector('#saved-project-filter');
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(input,${JSON.stringify(text)});
      input.dispatchEvent(new Event('input',{bubbles:true}));})()`);
    const opened = async (path: string) => {
      assert.equal(await wait(`!document.querySelector('dialog[open]') && document.querySelector('.welcome-subtitle')?.textContent.includes(${JSON.stringify(path)})`), true);
      assert.equal(await wait("!!document.activeElement?.closest('#catalog-prompt')"), true, "typing belongs to the opened project, not the dialog's origin");
      await frames();
      assert.equal(await evaluate("!!document.activeElement?.closest('#catalog-prompt')"), true, "focus remains in the new prompt after deferred restoration");
    };
    await command("Page.enable");
    await command("Runtime.enable");
    await command("Page.addScriptToEvaluateOnNewDocument", { source: "window.projectFocusErrors=[];window.addEventListener('error',e=>projectFocusErrors.push(e.message))" });
    await command("Emulation.setFocusEmulationEnabled", { enabled: true });
    await command("Emulation.setDeviceMetricsOverride", { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false });
    await command("Page.navigate", { url: pathToFileURL(page).href });
    assert.equal(await wait("!!document.querySelector('#catalog-prompt')"), true, exceptions.join("\n"));
    await evaluate("localStorage.setItem('settingsFixtureOwned','true');localStorage.setItem('settingsFixtureSecondProject','true');localStorage.setItem('archivedInfoFixture','true')");
    await command("Page.reload");
    assert.equal(await wait("!!document.querySelector('#session-prompt') && !!document.querySelector('#project-list')"), true);

    // The Explorer keeps what is open: a project opens and closes on its own, a session of another open project
    // opens from its row, a favorite goes first, and the next start shows the same.
    const scope = (id: string) => `document.querySelector('#project-list button[data-scope="${id}"]')`;
    const expanded = () => evaluate(`['project','other'].map(id=>${scope("'+id+'")}.getAttribute('aria-expanded')).join()`);
    const otherSession = `document.querySelector('#project-list .session-row > button[title="other-session"]')`;
    assert.equal(await expanded(), "true,false", "with nothing remembered the selected project is the one open");
    await t.test("moving a session offers other projects and confirms the captured source and target", async () => {
      await evaluate(`${scope("other")}.querySelector('.tree-twist').click()`);
      const trigger = `${otherSession}?.closest('.session-row').querySelector('.session-actions-trigger')`;
      assert.equal(await wait(`!!${trigger}`), true);
      const line = "[...document.querySelectorAll('.session-tab-popup [role=menuitem]')].find(item=>item.textContent.trim()==='Move to project…')";
      const dialog = "document.querySelector('dialog.move-session-dialog[open]')";
      const option = `${dialog}?.querySelector('[role=option]')`;
      const moves = "projectFocusFixture.moves";
      const openMove = async () => {
        await evaluate(`${trigger}.click()`);
        assert.equal(await wait(`!!${line}`), true);
        await evaluate(`${line}.click()`);
        assert.equal(await wait(`!!${option}`), true);
      };
      await openMove();
      assert.match(await evaluate(`${dialog}.querySelector('h2').textContent`), /Move other-session to another project/);
      assert.deepEqual(await evaluate(`[...${dialog}.querySelectorAll('[role=option] .reference-name')].map(row=>row.textContent)`), ["Project"]);
      await key("Escape", "Escape", 27);
      assert.equal(await wait(`!${dialog}`), true);
      assert.equal(await evaluate(`${moves}.length`), 0, "cancel sends no move");
      await openMove();
      await evaluate(`${option}.click()`);
      assert.equal(await wait(`${moves}.length===1 && ${option}?.getAttribute('aria-disabled')==='true'`), true);
      assert.deepEqual(await evaluate(`(({sessionId,projectId,projectPath,targetProjectId,targetProjectPath})=>({sessionId,projectId,projectPath,targetProjectId,targetProjectPath}))(${moves}[0].request)`),
        { sessionId: "other-session", projectId: "other", projectPath: "/fixture/other", targetProjectId: "project", targetProjectPath: "/fixture/project" });
      await evaluate(`(()=>{const {request,resolve}=${moves}[0];resolve({...request,hostEpoch:request.expectedHostEpoch,status:'target_missing',moved:[],warnings:[]})})()`);
      assert.equal(await wait(`!${dialog} && document.body.textContent.includes('The project to move the session to is gone or archived.')`), true);
      assert.equal(await evaluate("document.querySelector('.session-row[data-session-id=one] > button').getAttribute('aria-pressed')"), "true");
      await evaluate(`${scope("other")}.querySelector('.tree-twist').click()`);
    });
    await t.test("Info of an archived session opens recorded details above Saved Sessions", async () => {
      const browser = "document.querySelector('dialog.session-browser[open]')";
      const archived = `${browser}?.querySelector('.session-browser-archived')`;
      const info = "document.querySelector('dialog.session-info-dialog[open]')";
      for (const type of ["keyDown", "keyUp"]) await command("Input.dispatchKeyEvent",
        { type, key: "b", code: "KeyB", windowsVirtualKeyCode: 66, modifiers: 1 | 2 });
      assert.equal(await wait(`${archived}?.querySelector('.session-browser-count')?.textContent==='1'`), true);
      await evaluate(`${archived}.click()`);
      assert.equal(await wait(`${browser}?.querySelector('.session-browser-name')?.textContent==='Closed transcript'`), true);
      await evaluate(`[...${browser}.querySelectorAll('.archived-footer button')].find(button=>button.textContent==='Info…').click()`);
      assert.equal(await wait(`${info}?.querySelector('#session-info-saved + dl')?.textContent.includes('recorded-info')`), true);
      assert.match(await evaluate(`${info}.querySelector('#session-info-saved + dl').textContent`), /Closed transcript.*Archived/s);
      assert.equal(await evaluate(`${info}.querySelector('[aria-label="Refresh observed details"]').disabled`), true);
      await key("Escape", "Escape", 27);
      assert.equal(await wait(`!${info} && ${archived}?.getAttribute('aria-pressed')==='true'`), true);
      await evaluate(`${browser}.querySelector('.app-window-close').click()`);
      assert.equal(await wait(`!${browser}`), true);
    });
    await t.test("typing a session title does not render App", async t => {
      const input = `document.querySelector('.rename-popover input')`;
      const openRename = async () => {
        await evaluate("document.querySelector('#session-prompt').focus()");
        for (const type of ["keyDown", "keyUp"]) await command("Input.dispatchKeyEvent", { type, key: "R", code: "KeyR", windowsVirtualKeyCode: 82, modifiers: 2 | 8 });
        assert.equal(await wait(`${input} && document.activeElement===${input} && ${input}.selectionEnd===3`), true);
        assert.equal(await evaluate(`${input}.value`), "one", "each rename starts from the current title");
      };
      await openRename();
      const renders = await keystrokeRenders("new");
      assert.equal(await evaluate(`${input}.value`), "new");
      await key("Escape", "Escape", 27);
      assert.equal(await wait(`!${input}`), true);
      assert.equal(await evaluate("settingsShellFixture.renameRequests.length"), 0, "cancel sends no rename");
      await openRename();
      await command("Input.insertText", { text: "submitted title" });
      await evaluate("document.querySelector('.rename-popover button[type=submit]').click()");
      assert.equal(await wait(`settingsShellFixture.renameRequests[0]?.title==='submitted title' && ${input}?.disabled`), true);
      await evaluate("settingsShellFixture.releaseMutation('rename')");
      assert.equal(await wait(`${input}?.disabled && !!document.querySelector('.rename-popover [role=alert]')`), true, "an unconfirmed rename keeps its draft locked");
      assert.equal(await evaluate(`${input}.value`), "submitted title");
      await key("Escape", "Escape", 27);
      assert.equal(await wait(`!${input}`), true);
      t.diagnostic(`App commits per keystroke: ${renders.join(", ")}`);
      assert.deepEqual(renders, [0, 0, 0]);
    });
    await t.test("typing a project name does not render App", async t => {
      const input = `document.querySelector('.rename-popover input')`;
      const openRename = async () => {
        await evaluate(`${scope("project")}.focus()`);
        await key("F2", "F2", 113);
        assert.equal(await wait("settingsShellFixture.projectNameReads.length===1"), true);
        await evaluate("settingsShellFixture.releaseProjectName()");
        assert.equal(await wait(`${input} && document.activeElement===${input} && ${input}.selectionEnd===13`), true);
        assert.equal(await evaluate(`${input}.value`), "Original name", "the form starts from the host's project name");
      };
      await evaluate("localStorage.setItem('draftTabFixture','true')");
      try {
        await openRename();
        const renders = await keystrokeRenders("new");
        assert.equal(await evaluate(`${input}.value`), "new");
        await key("Escape", "Escape", 27);
        assert.equal(await wait(`!${input}`), true);
        assert.equal(await evaluate("settingsShellFixture.projectRenames.length"), 0, "cancel sends no rename");
        await openRename();
        await command("Input.insertText", { text: "submitted project name" });
        await evaluate("document.querySelector('.rename-popover button[type=submit]').click()");
        assert.equal(await wait(`settingsShellFixture.projectRenames[0]?.request.displayName==='submitted project name' && ${input}?.disabled`), true);
        await evaluate(`(() => {
          const {request,resolve}=settingsShellFixture.projectRenames[0];
          resolve({...request,hostEpoch:request.expectedHostEpoch,status:'conflict'});
        })()`);
        assert.equal(await wait(`${input}?.disabled && document.querySelector('.rename-popover [role=alert]')?.textContent.includes('project file changed')`), true);
        assert.equal(await evaluate(`${input}.value`), "submitted project name", "a conflict preserves the draft");
        await key("Escape", "Escape", 27);
        assert.equal(await wait(`!${input}`), true);
        t.diagnostic(`App commits per keystroke: ${renders.join(", ")}`);
        assert.deepEqual(renders, [0, 0, 0]);
      } finally {
        await evaluate("localStorage.removeItem('draftTabFixture')");
      }
    });
    await t.test("typing a Settings search does not render App", async t => {
      const input = `document.querySelector('.settings-search-field input')`;
      await evaluate("document.querySelector('button.activity-settings').click()");
      assert.equal(await wait(`${input} && document.activeElement===${input}`), true);
      const renders = await keystrokeRenders("darker");
      assert.equal(await evaluate(`${input}.value`), "darker");
      assert.equal(await wait(`!!document.querySelector('.settings-search-results [data-setting-result="appearance.darker"]')`), true);
      // Enter opens the setting on the same page that Settings was on before the search.
      await key("Enter", "Enter", 13);
      assert.equal(await wait(`!document.querySelector('.settings-search-results') && document.querySelector('.settings-dialog-content [data-glow]')?.getAttribute('data-setting')==='appearance.darker'`), true);
      assert.equal(await evaluate(`${input}.value`), "");
      await key("Escape", "Escape", 27);
      assert.equal(await wait(`!${input}`), true);
      t.diagnostic(`App commits per keystroke: ${renders.join(", ")}`);
      assert.deepEqual(renders, [0, 0, 0, 0, 0, 0]);
    });
    await t.test("typing in the sidebar applies one settled filter", async t => {
      const input = "document.querySelector('.sidebar-filter input')";
      const one = `document.querySelector('.session-row[data-session-id="one"]')`;
      const two = `document.querySelector('.session-row[data-session-id="two"]')`;
      await evaluate(`${input}.focus()`);
      await frames();
      assert.equal(await evaluate(`!!${one} && !!${two}`), true);
      // Dispatch the burst in one browser task, so Node or DevTools delays cannot turn it into separate pauses.
      const { strokes, lastInputAt } = await evaluate(`(() => {
        const field=${input};
        const setValue=Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set;
        const marks=() => performance.getEntriesByName("${appRender}", "mark");
        performance.clearMarks("${appRender}");
        let lastInputAt=0;
        const strokes=['t','tw','two'].map(value => {
          lastInputAt=performance.now();
          setValue.call(field,value);
          field.dispatchEvent(new Event('input',{bubbles:true}));
          return {value:field.value,renders:marks().length,originalRow:!!${one}};
        });
        return {strokes,lastInputAt};
      })()`);
      assert.equal(await wait(`!${one} && !!${two}`), true, "the paused query narrows the list");
      await frames();
      const commits = await evaluate(`performance.getEntriesByName("${appRender}", "mark").map(mark => Math.round(mark.startTime - ${lastInputAt}))`);
      await evaluate(`${scope("project")}.querySelector('.tree-twist').click()`);
      assert.equal(await wait(`${scope("project")}.getAttribute('aria-expanded')==='false'`), true, "a matching group can be folded temporarily");
      await evaluate(`${input}.focus()`);
      await frames();
      await resetAppRenders();
      await key("Escape", "Escape", 27);
      assert.equal(await wait(`${input}.value==='' && !!${one} && !!${two} && ${scope("project")}.getAttribute('aria-expanded')==='true'`), true, "Escape restores the original open group");
      await frames();
      const cleared = await appRenders();
      t.diagnostic(`App commits during burst: ${strokes.map((stroke: { renders: number }) => stroke.renders).join(", ")} cumulative; offsets from last input: ${commits.join(", ")} ms; clearing: ${cleared} commit(s)`);
      assert.deepEqual(strokes, ["t", "tw", "two"].map(value => ({ value, renders: 0, originalRow: true })));
      assert.equal(commits.length, 1, "the settled value commits once");
      assert.equal(cleared, 1, "clearing the value and its temporary folds commits once");
    });
    await t.test("deleting a project always asks and says why the host refused", async () => {
      const form = "document.querySelector('.confirm-form')";
      const cancel = `${form}?.querySelector('.rename-actions button:first-child')`;
      const remove = `${form}.querySelector('.rename-actions button:last-child')`;
      const requests = "projectFocusFixture.deletions";
      const openDelete = async () => {
        const line = "[...document.querySelectorAll('.bp6-menu-item')].find(item=>item.textContent==='Delete project…')";
        await evaluate(`document.querySelector('button[aria-label="Project actions"]').click()`);
        assert.equal(await wait(`!!${line}`), true);
        await evaluate(`${line}.click()`);
        // The menu the question was asked from is gone before a key is pressed: while it closes, it is the menu that
        // takes Escape, and the question stays.
        assert.equal(await wait(`${form}?.textContent.includes('Delete this project?') && document.activeElement===${cancel} && !${line}`), true);
      };
      await openDelete();
      assert.equal(await evaluate(`${form}.querySelector('.confirm-subject').textContent`), "Project");
      assert.equal(await evaluate(`${form}.querySelector('input[type=checkbox]')`), null, "the question cannot be skipped");
      await key("Escape", "Escape", 27);
      assert.equal(await wait(`!${form}`), true);
      assert.equal(await evaluate(`${requests}.length`), 0, "cancel sends no deletion");
      await openDelete();
      await evaluate(`${remove}.click()`);
      assert.equal(await wait(`${requests}.length===1 && ${cancel}.disabled`), true);
      assert.deepEqual(await evaluate(`(({projectId, projectPath, confirmedName, confirmed})=>({projectId, projectPath, confirmedName, confirmed}))(${requests}[0].request)`),
        { projectId: "project", projectPath: "/fixture/project", confirmedName: "Project", confirmed: true });
      await evaluate(`(()=>{const {request,resolve}=${requests}[0];resolve({status:'session_in_use',hostEpoch:request.expectedHostEpoch,projectId:request.projectId,projectPath:request.projectPath})})()`);
      assert.equal(await wait(`${form}?.querySelector('.confirm-error')?.textContent.includes('running or waits for an answer') && !${cancel}.disabled`), true);
      await evaluate(`${cancel}.click()`);
      assert.equal(await wait(`!${form} && ${scope("project")}.getAttribute('aria-pressed')==='true'`), true);
    });
    await evaluate(`${scope("other")}.querySelector('.tree-twist').click()`);
    assert.equal(await wait(`!!${otherSession}`), true);
    assert.equal(await evaluate(`${scope("project")}.getAttribute('aria-pressed')+${scope("other")}.getAttribute('aria-pressed')`), "truefalse", "the twist opens a project without selecting it");
    // Arrows: left closes a project, right opens it, down goes to its first session and left comes back from it.
    await evaluate(`${scope("project")}.focus()`);
    await key("ArrowLeft", "ArrowLeft", 37);
    assert.equal(await wait(`${scope("project")}.getAttribute('aria-expanded')==='false'`), true);
    await key("ArrowRight", "ArrowRight", 39); await key("ArrowDown", "ArrowDown", 40);
    assert.equal(await wait("document.activeElement?.parentElement?.classList.contains('session-row')===true"), true);
    await key("ArrowLeft", "ArrowLeft", 37);
    assert.equal(await wait(`document.activeElement===${scope("project")}`), true);
    // The row of a session in the other open project opens it there, and the keyboard stays on that session.
    await evaluate(`${otherSession}.click()`);
    assert.equal(await wait(`${scope("other")}.getAttribute('aria-pressed')==='true' && document.activeElement?.getAttribute('aria-pressed')==='true' && document.activeElement.title==='other-session'`), true);
    assert.equal(await expanded(), "true,true");
    // A favorite is listed first, under a title of its own.
    await evaluate(`${scope("other")}.parentElement.querySelector('.project-favorite-trigger').click()`);
    assert.equal(await wait("document.querySelector('#project-list > li')?.classList.contains('project-section') && document.querySelector('#project-list button[data-scope]').dataset.scope==='other'"), true);
    await command("Page.reload");
    assert.equal(await wait("!!document.querySelector('#session-prompt') && !!document.querySelector('#project-list')"), true);
    assert.equal(await expanded(), "true,true", "what was open is open at the next start");
    assert.equal(await evaluate("document.querySelector('#project-list button[data-scope]').dataset.scope"), "other", "and the favorite is still first");
    // Collapse all closes every project; what follows starts from one open project and no favorite.
    await evaluate(`${scope("other")}.parentElement.querySelector('.project-favorite-trigger').click()`);
    await evaluate(`document.querySelector('button[aria-label="Collapse all"]').click()`);
    assert.equal(await wait("!document.querySelector('#project-list .project-section')"), true);
    assert.equal(await expanded(), "false,false");
    await evaluate(`${scope("project")}.querySelector('.tree-twist').click()`);
    assert.equal(await expanded(), "true,false");

    // Closing the window asks, until an answer is remembered, whether CodeAlta keeps running. Keep running has
    // the focus, the arrows move between the answers around the ends, and Escape leaves everything as it was.
    const closeQuestion = "document.querySelector('.close-window-dialog')";
    const closeWindow = async () => {
      await evaluate("projectFocusFixture.shell.length=0;projectFocusFixture.notify({kind:'confirm-close',runningSessions:0,busyTerminals:0})");
      assert.equal(await wait(`!!${closeQuestion} && document.activeElement?.textContent==='Keep running'`), true, "the default answer has the focus");
    };
    const arrow = async (name: "ArrowLeft" | "ArrowRight") => { await key(name, name, name === "ArrowLeft" ? 37 : 39); return evaluate("document.activeElement?.textContent"); };
    const enter = async () => {
      await command("Input.dispatchKeyEvent", { type: "keyDown", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13, text: "\r" });
      await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13 });
    };
    const asked = () => evaluate("projectFocusFixture.shell.join()");
    await evaluate(`window.closeOrigin=document.querySelector('button[aria-label="Collapse all"]');closeOrigin.focus()`);
    await closeWindow();
    assert.equal(await evaluate(`${closeQuestion}.textContent.includes('With its window closed, CodeAlta stays in the notification area')`), true);
    assert.deepEqual([await arrow("ArrowLeft"), await arrow("ArrowLeft"), await arrow("ArrowLeft")], ["Exit CodeAlta", "Cancel", "Keep running"]);
    assert.deepEqual([await arrow("ArrowRight"), await arrow("ArrowRight"), await arrow("ArrowRight")], ["Cancel", "Exit CodeAlta", "Keep running"]);
    await key("Escape", "Escape", 27);
    assert.equal(await wait(`!${closeQuestion} && document.activeElement===closeOrigin`), true, "Escape closes the question, not the window");
    assert.equal(await asked(), "", "and asks nothing of the host");
    // Enter keeps CodeAlta running, this once: nothing is remembered without the check box.
    await closeWindow(); await enter();
    assert.equal(await wait(`!${closeQuestion}`), true);
    assert.equal(await asked(), "hide");
    // With the check box the answer is remembered; Enter chooses the default from the check box as well.
    await closeWindow();
    await evaluate(`${closeQuestion}.querySelector('input[type=checkbox]').click();${closeQuestion}.querySelector('input[type=checkbox]').focus()`);
    await enter();
    assert.equal(await wait(`!${closeQuestion}`), true);
    assert.equal(await asked(), "setOnClose:keep,hide");
    // Exit is the page's own exit, which has its questions about unsaved files and running sessions.
    await closeWindow();
    await evaluate(`${closeQuestion}.querySelector('input[type=checkbox]').click();${closeQuestion}.querySelector('.bp6-intent-primary').focus()`);
    assert.equal(await arrow("ArrowLeft"), "Exit CodeAlta");
    await enter();
    assert.equal(await wait(`!${closeQuestion} && projectFocusFixture.shell.length===2`), true);
    assert.equal(await asked(), "setOnClose:exit,exit");
    // The settings show what was remembered, and bring the question back.
    await evaluate(`document.querySelector('button.activity-settings').click()`);
    assert.equal(await wait("!!document.querySelector('.settings-dialog-navigation')"), true);
    await evaluate(`[...document.querySelectorAll('.settings-dialog-navigation button[data-settings-section]')].find(button=>button.textContent==='General').click()`);
    assert.equal(await wait("document.querySelector('#settings-on-close')?.value==='exit'"), true);
    assert.deepEqual(await evaluate("Array.from(document.querySelector('#settings-on-close').options,option=>option.textContent)"), ["Ask each time", "Keep running", "Exit CodeAlta"]);
    await evaluate(`(()=>{const select=document.querySelector('#settings-on-close');
      Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype,'value').set.call(select,'ask');
      select.dispatchEvent(new Event('change',{bubbles:true}));})()`);
    assert.equal(await wait("projectFocusFixture.shell.at(-1)==='setOnClose:ask' && document.querySelector('#settings-on-close').value==='ask'"), true);
    // A window of the application in front does not hide the question: it is asked inside that window, and
    // Escape closes the question alone.
    await closeWindow();
    assert.equal(await evaluate(`${closeQuestion}.closest('dialog[open]')?.contains(document.querySelector('#settings-on-close'))`), true);
    await key("Escape", "Escape", 27);
    assert.equal(await wait(`!${closeQuestion}`), true);
    await frames();
    assert.equal(await evaluate("!!document.querySelector('#settings-on-close') && !!document.activeElement?.closest('dialog[open]')"), true, "the settings stay open, with the keyboard");
    await key("Escape", "Escape", 27);
    assert.equal(await wait("!document.querySelector('#settings-on-close')"), true);

    // Cancel keeps the origin instead of focusing an unrelated project draft.
    await evaluate(`window.projectFocusOrigin=document.querySelector('button[aria-label="Add a project folder"]');projectFocusOrigin.focus()`);
    await open(); await key("Escape", "Escape", 27);
    assert.equal(await wait("!document.querySelector('dialog[open]') && document.activeElement===projectFocusOrigin"), true);

    // "+" goes straight to the folder dialog. A canceled dialog opens no window.
    await evaluate("projectFocusFixture.pick={status:'canceled',path:null};projectFocusOrigin.click()");
    assert.equal(await wait("projectFocusFixture.picks.length===1"), true);
    await frames();
    assert.equal(await evaluate("!document.querySelector('dialog[open]')"), true);
    assert.deepEqual(await evaluate("projectFocusFixture.picks[0]"), { title: "Add a project folder", initialDirectory: null });
    // A folder that is no project yet is shown in the window, checked and ready to be trusted.
    await evaluate("projectFocusFixture.pick={status:'ok',path:'C:/fixture/picked'};projectFocusOrigin.click()");
    assert.equal(await wait("document.querySelector('.project-import-confirm code')?.textContent==='C:/fixture/picked'"), true);
    assert.equal(await evaluate("document.querySelector('#saved-project-filter').value"), "C:/fixture/picked");
    assert.equal(await wait("document.activeElement===document.querySelector('.project-import-confirm button')"), true, "Enter trusts the picked folder");
    const trustSpacing = () => evaluate(`(()=>{
      const row=document.querySelector('.project-import-confirm'), button=row.querySelector('button');
      const r=row.getBoundingClientRect(), b=button.getBoundingClientRect();
      return {right:r.right-b.right, top:b.top-r.top, bottom:r.bottom-b.bottom,
        overflow:row.scrollWidth>row.clientWidth};
    })()`);
    await frames();
    for (const width of [1280, 900]) {
      await command("Emulation.setDeviceMetricsOverride", { width, height: width === 900 ? 650 : 900, deviceScaleFactor: 1, mobile: false });
      await frames();
      const spacing = await trustSpacing();
      assert.ok(spacing.right >= 12 && spacing.top >= 10 && spacing.bottom >= 10,
        `the trust button has standard insets at viewport width ${width}: ${JSON.stringify(spacing)}`);
      assert.equal(spacing.overflow, false, "the checked folder and trust button fit inside the row");
    }
    await command("Emulation.setDeviceMetricsOverride", { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false });
    // In the window, Ctrl+O and the browse button open the folder dialog in the folder the field names.
    await evaluate("projectFocusFixture.pick={status:'ok',path:'C:/fixture/browsed'}");
    await key("o", "KeyO", 79, true);
    assert.equal(await wait("document.querySelector('.project-import-confirm code')?.textContent==='C:/fixture/browsed'"), true);
    assert.equal(await evaluate("projectFocusFixture.picks[2].initialDirectory"), "C:/fixture/picked");
    await evaluate("projectFocusFixture.pick={status:'canceled',path:null};document.querySelector('.open-project-browse').click()");
    assert.equal(await wait("projectFocusFixture.picks.length===4 && document.activeElement?.id==='saved-project-filter'"), true);
    assert.equal(await evaluate("document.querySelector('.project-import-confirm code')?.textContent"), "C:/fixture/browsed", "a canceled dialog keeps the checked folder");
    // A system without a folder dialog says so, and the path can still be typed.
    await evaluate("projectFocusFixture.pick={status:'unavailable',path:null};document.querySelector('.open-project-browse').click()");
    assert.equal(await wait("document.querySelector('.open-project-notice.error-text')?.textContent.includes('no folder dialog')"), true);
    await key("Escape", "Escape", 27);
    assert.equal(await wait("!document.querySelector('dialog[open]')"), true);
    assert.equal(await evaluate("projectFocusFixture.imports.filter(r=>r.confirmed).length"), 0, "choosing a folder trusts nothing");
    // A folder that is already a project is opened without the window.
    await evaluate("projectFocusFixture.pick={status:'ok',path:'/fixture/other/'};projectFocusOrigin.focus();projectFocusOrigin.click()");
    await opened("/fixture/other");
    assert.equal(await evaluate("projectFocusFixture.imports.length"), 2, "only the two picked folders were checked");
    await evaluate("projectFocusFixture.imports.length=0;projectFocusFixture.pick={status:'unavailable',path:null}");

    // Opening from a non-editor control must put real keyboard input into the new prompt.
    await open(); await filter("Other project"); await key("Enter", "Enter", 13);
    await opened("/fixture/other");
    await command("Input.insertText", { text: "preserved project draft" });
    assert.equal(await wait("document.querySelector('#catalog-prompt .view-lines')?.textContent.replaceAll('\\u00a0',' ').includes('preserved project draft')"), true);
    await evaluate("window.projectFocusEditor=document.activeElement;true");
    await open(); await key("Escape", "Escape", 27);
    assert.equal(await wait("!document.querySelector('dialog[open]') && document.activeElement===projectFocusEditor"), true);

    // Reopening the same project still focuses its retained Monaco editor and preserves the draft.
    await evaluate("projectFocusOrigin.focus();window.projectFocusPrompt=document.querySelector('#catalog-prompt');true");
    await open(); await filter("Other project"); await key("Enter", "Enter", 13);
    await opened("/fixture/other");
    assert.equal(await evaluate("projectFocusPrompt===document.querySelector('#catalog-prompt') && projectFocusPrompt.textContent.replaceAll('\\u00a0',' ').includes('preserved project draft')"), true);

    // A retained existing-session editor must not reclaim focus after project navigation.
    await evaluate(`[...document.querySelectorAll('.session-dock [data-session-node]')].find(n=>n.textContent.startsWith('one -')).closest('[role=tab]').click()`);
    assert.equal(await wait("!!document.querySelector('#session-prompt')"), true);
    await evaluate("document.querySelector('#session-prompt').focus()");
    // The search of the window offers Compact exactly when the Compact control of the composer in front acts, and
    // otherwise says why in the words of that control.
    await key("p", "KeyP", 80, true);
    assert.equal(await wait("document.activeElement?.id==='search-input'"), true);
    await command("Input.insertText", { text: "/compact" });
    const compactRow = `[...document.querySelectorAll('.global-search-row')].find(row=>row.querySelector('.global-search-slash')?.textContent==='/compact')`;
    assert.equal(await wait(`!!${compactRow}`), true);
    const picker = await evaluate(`(()=>{const control=document.querySelector('[data-composer-command="compact"]');const row=${compactRow};
      return {control:!!control,disabled:control?.disabled,row:row.getAttribute('aria-disabled'),detail:row.querySelector('.global-search-detail').textContent,
        reason:control?.dataset.unavailable??null}})()`);
    assert.equal(picker.control, true, "the composer in front marks its Compact control");
    assert.equal(picker.row, String(picker.disabled), JSON.stringify(picker));
    if (picker.disabled) assert.equal(picker.detail, picker.reason, JSON.stringify(picker));
    await key("Escape", "Escape", 27);
    assert.equal(await wait("!document.querySelector('dialog[open]')"), true);
    await evaluate("document.querySelector('#session-prompt').focus()");
    // Its shortcut says the same in a notice when the command cannot run.
    if (picker.disabled) {
      await key("F11", "F11", 122, true);
      assert.equal(await wait(`[...document.querySelectorAll('.bp6-toast')].some(toast=>toast.textContent.includes(${JSON.stringify(`Compact: ${picker.reason}`)}))`), true);
    }
    await open(); await filter("Other project"); await key("Enter", "Enter", 13);
    await opened("/fixture/other");
    assert.equal(await evaluate("document.querySelector('#catalog-prompt').textContent.replaceAll('\\u00a0',' ').includes('preserved project draft')"), true);

    // The search of the window (Ctrl+P): a command chosen in it runs once the search has closed, a project it finds
    // is selected with the keyboard in its prompt, and Escape gives the keyboard back where it was.
    const search = async (text: string) => {
      await key("p", "KeyP", 80, true);
      assert.equal(await wait("document.activeElement?.id==='search-input'"), true);
      if (text) await command("Input.insertText", { text });
    };
    await search("/help");
    assert.equal(await wait(`document.querySelector('.global-search-row[aria-selected="true"] .global-search-slash')?.textContent==='/help'`), true);
    assert.equal(await evaluate(`[...document.querySelectorAll('.global-search-categories button')].filter(button=>!button.disabled).map(button=>button.textContent).join()`), "Commands2", "/help first, then the user guide, which is found by the same word");
    await key("Enter", "Enter", 13);
    assert.equal(await wait("!document.querySelector('dialog.global-search') && !!document.querySelector('dialog.command-help-dialog[open]')"), true, "a command runs once the search has closed");
    await key("Escape", "Escape", 27);
    assert.equal(await wait("!document.querySelector('dialog[open]')"), true);
    await search("fixture/project");
    assert.equal(await wait(`document.querySelectorAll('.global-search-row[data-kind="project"]').length===1`), true);
    assert.equal(await evaluate(`document.querySelector('.global-search-row[data-kind="project"] mark')?.textContent`), "fixture/project");
    // Tab goes through the categories, and the keyboard stays in the field.
    await key("Tab", "Tab", 9); await key("Tab", "Tab", 9);
    assert.equal(await wait(`document.querySelector('.global-search-categories [aria-selected="true"]')?.textContent.startsWith('Projects') && document.activeElement?.id==='search-input'`), true);
    assert.equal(await evaluate("document.querySelectorAll('.global-search-row').length"), 1);
    await key("Enter", "Enter", 13);
    await opened("/fixture/project");
    await search("");
    assert.equal(await wait("document.querySelectorAll('.global-search-group').length>=2"), true, "nothing typed lists the recent sessions, the projects and the commands");
    await key("Escape", "Escape", 27);
    assert.equal(await wait("!document.querySelector('dialog[open]') && !!document.activeElement?.closest('#catalog-prompt')"), true, "Escape gives the keyboard back");
    // The Explorer has one field: its filter, which narrows it in place; the search of the window looks through everything.
    assert.equal(await evaluate("[...document.querySelectorAll('#project-rail input')].map(input => input.closest('.sidebar-filter') ? 'filter' : 'other').join()"), "filter");

    // Successful folder import closes through a different asynchronous path.
    await evaluate("projectFocusOrigin.focus()");
    await open(); await filter("C:/fixture/imported"); await key("Enter", "Enter", 13);
    assert.equal(await wait("!!document.querySelector('.project-import-confirm button')"), true);
    await evaluate("document.querySelector('.project-import-confirm button').click()");
    await opened("C:/fixture/imported");
    assert.deepEqual(await evaluate("projectFocusFixture.imports.map(r=>r.confirmed)"), [false, true]);
    assert.equal(await evaluate("settingsShellFixture.sends.length"), 0);

    // Catalog-only navigation also focuses its draft, including in a narrow workspace.
    await evaluate("localStorage.setItem('settingsFixtureOwned','false')");
    await command("Emulation.setDeviceMetricsOverride", { width: 390, height: 650, deviceScaleFactor: 1, mobile: false });
    await command("Page.reload");
    assert.equal(await wait("!!document.querySelector('#catalog-prompt')"), true);
    await evaluate(`document.querySelector('button[aria-label="Search"]').focus()`);
    await open(); await filter("Other project"); await key("Enter", "Enter", 13);
    await opened("/fixture/other");
    assert.equal(await evaluate("projectFocusFixture.imports.length"), 0);
    assert.equal(await evaluate("settingsShellFixture.sends.length"), 0);
    assert.deepEqual(await evaluate("projectFocusErrors"), []);
    assert.deepEqual(exceptions, []);
  } finally {
    // Edge's launcher can exit while the browser it started goes on: the browser itself is asked to close.
    if (socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify({ id: 9999, method: "Browser.close" }));
    socket?.close(); await endBrowser(browser); await rm(root, { recursive: true, force: true, maxRetries: 8, retryDelay: 100 });
  }
});
