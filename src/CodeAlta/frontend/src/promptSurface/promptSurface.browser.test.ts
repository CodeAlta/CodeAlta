import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { readFileSync } from "node:fs";
import { mkdir, mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import { build } from "esbuild";
import { browserBaseArgs, browserExecutable, endBrowser, waitForBrowserPort } from "../browserTarget";
import { devToolsAnswerLimit, pageWaitLimit, testLimit, testLimitRanOut } from "../testTime";

const edge = browserExecutable;
/** A folder to keep a picture of each width in, for a person to look at; none by default. */
const shots = process.env.CODEALTA_SURFACE_SHOTS;

// Mounts the production prompt surface (the owned composer with the Workspace chip, the MCP status and the sub-agents)
// with the production styles, and checks it at the widths of a desktop, a laptop, a narrow window, a 600-px pane and a
// phone-like pane, in both themes, idle and running, and in a split view: one row above the editor, one below, nothing
// out of the surface, the tokens of the context always shown, and the meters folded into the `⋯` menu last.
test("the prompt surface keeps one row above and one below the editor at every width", { skip: !edge, timeout: testLimit(180_000) }, async () => {
  const root = await mkdtemp(join(tmpdir(), "codealta-prompt-surface-"));
  let browser: ReturnType<typeof spawn> | undefined;
  let socket: WebSocket | undefined;
  try {
    await build({ entryPoints: [fileURLToPath(new URL("./promptSurface.mount.tsx", import.meta.url))], outfile: join(root, "fixture.js"),
      bundle: true, platform: "browser", format: "iife", loader: { ".css": "empty", ".flf": "text", ".svg": "dataurl" },
      define: { "import.meta.env.VITE_DEMO_MODE": '"false"' }, plugins: [{ name: "isolated-surface", setup(bundle) {
        bundle.onResolve({ filter: /^#neoastra$/ }, () => ({ path: fileURLToPath(new URL("./promptSurface.neoastra.mount.ts", import.meta.url)) }));
        bundle.onResolve({ filter: /^monaco-editor\/.*\?worker$/ }, args => ({ path: args.path, namespace: "fixture-worker" }));
        bundle.onLoad({ filter: /.*/, namespace: "fixture-worker" }, async () => {
          const worker = await build({ entryPoints: [fileURLToPath(new URL("../../node_modules/monaco-editor/esm/vs/editor/editor.worker.js", import.meta.url))],
            bundle: true, platform: "browser", format: "iife", write: false });
          return { loader: "js", contents: `export default class extends Worker { constructor() {
            const url=URL.createObjectURL(new Blob([${JSON.stringify(worker.outputFiles[0].text)}],{type:"text/javascript"}));
            super(url); URL.revokeObjectURL(url);
          } }` };
        });
      } }] });
    await writeFile(join(root, "style.css"), readFileSync(new URL("../../node_modules/@blueprintjs/core/lib/css/blueprint.css", import.meta.url), "utf8")
      + readFileSync(new URL("../style.css", import.meta.url), "utf8") + readFileSync(new URL("../worktrees/worktrees.css", import.meta.url), "utf8")
      + readFileSync(new URL("../speech/speech.css", import.meta.url), "utf8"));
    const page = join(root, "fixture.html");
    // The fixture loads no Monaco styles: its input area is hidden as Monaco's own styles hide it.
    await writeFile(page, '<!doctype html><html data-theme="dark" class="bp6-dark"><head><meta charset="utf-8"><link rel="stylesheet" href="style.css">'
      + '<style>.prompt-editor .ime-text-area { opacity: 0; }</style></head><body><div id="app"></div><script src="fixture.js"></script></body></html>');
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
      assert.equal(value.exceptionDetails, undefined, JSON.stringify(value.exceptionDetails)); return value.result?.value;
    };
    const wait = (condition: string) => evaluate(`new Promise(resolve=>{const end=Date.now()+${pageWaitLimit};const tick=()=>{if(${condition})resolve(true);
      else if(Date.now()>end)resolve(false);else setTimeout(tick,20)};tick()})`);
    const size = (width: number) => command("Emulation.setDeviceMetricsOverride", { width, height: 700, deviceScaleFactor: 1, mobile: false });
    const theme = (name: "dark" | "light") => evaluate(`document.documentElement.dataset.theme='${name}';document.documentElement.classList.toggle('bp6-dark',${name === "dark"})`);
    // The whole page, or the element of `selector` at twice its size.
    const picture = async (name: string, selector?: string) => {
      if (!shots) return;
      await mkdir(shots, { recursive: true });
      const clip = selector ? await evaluate(`(()=>{const rect=document.querySelector(${JSON.stringify(selector)}).getBoundingClientRect();
        return {x:rect.left-4,y:rect.top-4,width:rect.width+8,height:rect.height+8,scale:2}})()`) : undefined;
      const shot = await command("Page.captureScreenshot", { format: "png", ...(clip ? { clip } : {}) });
      await writeFile(join(shots, `${name}.png`), Buffer.from(shot.data, "base64"));
    };
    // What a surface shows, measured: the rows, what overflows, and what is visible.
    const measure = (index = 0) => evaluate(`(()=>{const surface=document.querySelectorAll('.prompt-surface')[${index}];const box=element=>element?element.getBoundingClientRect():null;
      const visible=selector=>{const element=surface.querySelector(selector);if(!element)return false;const rect=element.getBoundingClientRect();
        const style=getComputedStyle(element);return rect.width>0&&rect.height>0&&style.visibility!=='hidden'&&!element.closest('details:not([open]) > div')
          &&rect.left>=box(surface).left-1&&rect.right<=box(surface).right+1};
      // The Agent chip ends before the meters begin.
      const chip=box(surface.querySelector('.composer-selection')),end=box(surface.querySelector('.prompt-surface-end'));
      const name=surface.querySelector('.composer-selection-model-name'),provider=surface.querySelector('.composer-selection-provider-name');
      // A part is gone when it has no width or lies below the line of the chip (the provider wraps there when it has no room).
      const line=box(surface.querySelector('.composer-selection-model-line'));
      const shown=element=>{const rect=element.getBoundingClientRect();
        return rect.width>0&&rect.top<line.bottom-1?(element.scrollWidth<=element.clientWidth+1&&rect.right<=line.right+1?'whole':'cut'):'hidden'};
      return {density:surface.dataset.density,width:Math.round(box(surface).width),apart:chip.right<=end.left+1,
        // The logos shown in the part of the provider and the model, by their brand, from left to right.
        logos:(()=>{const part=box(surface.querySelector('.composer-selection-model'));return [...surface.querySelectorAll('.composer-selection-model :is(svg, img)')]
          .filter(icon=>{const rect=icon.getBoundingClientRect();return rect.width>0&&rect.top<line.bottom-1&&rect.bottom>part.top&&rect.right<=part.right+1})
          .sort((a,b)=>a.getBoundingClientRect().left-b.getBoundingClientRect().left).map(icon=>icon.closest('[data-brand]')?.dataset.brand??'icon')})(),
        model:shown(name),provider:shown(provider),providerText:provider.textContent,chipTitle:surface.querySelector('.composer-selection').title,
        reasoning:Math.round(surface.querySelector('.composer-selection-reasoning')?.getBoundingClientRect().width??0),
        agentIcon:(()=>{const part=surface.querySelector('.composer-selection-agent'),icon=part.querySelector('svg');if(!icon||!part.getBoundingClientRect().width)return false;
          const rect=icon.getBoundingClientRect();return rect.width>0&&rect.right<=box(part).right+1})(),
        glyph:visible('.background-tasks-glyph'),
        top:Math.round(box(surface.querySelector('.prompt-surface-top')).height),bottom:Math.round(box(surface.querySelector('.composer-toolbar')).height),
        overflow:surface.scrollWidth>surface.clientWidth+1||document.documentElement.scrollWidth>document.documentElement.clientWidth+1,
        chipPartOverflow:[...surface.querySelectorAll('.workspace-chip-changes, .workspace-chip-artifact, .workspace-chip-editor, .workspace-chip-terminal')].some(el=>el.getBoundingClientRect().width>0&&el.scrollWidth>el.clientWidth+1),
        tokens:visible('.context-usage-tokens')?surface.querySelector('.context-usage-tokens').textContent:null,
        speed:visible('.context-usage + .prompt-generation-rate')?surface.querySelector('.prompt-generation-rate').textContent:null,
        cache:visible('.prompt-cache-countdown')?surface.querySelector('.prompt-cache-countdown').textContent:null,
        signIn:visible('.sign-in-end')?visible('.sign-in-end > span')?surface.querySelector('.sign-in-end').textContent:'icon':null,
        // The usage of the provider: the periods and percentages in words, its bars or the line for none, and no ring, which is the context.
        usage:(()=>{const trigger=surface.querySelector('.provider-usage-trigger'),rect=box(trigger);
          const words=selector=>[...trigger.querySelectorAll(selector)].filter(element=>element.getBoundingClientRect().width>0).map(element=>element.textContent);
          const bars=[...trigger.querySelectorAll('.provider-usage-bar')].map(box);
          return {shown:visible('.provider-usage-trigger'),periods:words('.provider-usage-period'),percents:words('.provider-usage-percent'),bars:bars.length,
            width:Math.round(rect.width),inside:bars.every(bar=>bar.width>=11&&bar.left>=rect.left&&bar.right<=rect.right&&bar.bottom<=rect.bottom)&&rect.right<=box(surface.querySelector('.context-usage')).left+1,
            rings:trigger.querySelectorAll('.context-usage-ring').length}})(),
        send:visible('[aria-label="Send"]'),stop:visible('[aria-label="Cancel observed run"]'),workspace:visible('.workspace-chip'),browser:visible('.composer-browser-split'),mcp:visible('.composer-plugin-status-item'),
        agent:visible('.composer-selection'),more:visible('.prompt-surface-more-button'),subAgents:visible('.prompt-surface-meters .sub-agents-chip'),
        folded:!!surface.querySelector('.prompt-surface-folded .sub-agents-chip'),mark:surface.querySelector('.prompt-surface-more-mark')?.textContent??null,
        jobs:visible('.background-tasks-status')}})()`);
    // The percentages of the usage of the provider go before the periods, and its bars always stay.
    const assertUsage = (seen: any, periods: string[], percents: string[], where: string) => {
      const { width, ...usage } = seen.usage;
      assert.deepEqual(usage, { shown: true, periods: seen.density === "tiny" ? [] : periods, percents: seen.density === "wide" || seen.density === "medium" ? percents : [],
        bars: periods.length, inside: true, rings: 0 }, `the usage of the provider at ${where}`);
      // Where room is short, what it takes is taken from the name of the model.
      if (seen.density === "narrow" || seen.density === "tiny") assert.ok(width <= (seen.density === "tiny" ? 20 : 40), `the usage of the provider leaves the model its room at ${where}`);
    };
    // The microphone of a composer: inside its surface, after the `⋯` menu, just before Send.
    const microphone = (index = 0) => evaluate(`(()=>{const surface=document.querySelectorAll('.prompt-surface')[${index}];const mic=surface.querySelector('.speech-button');
      if(!mic)return null;const box=surface.getBoundingClientRect(),rect=mic.getBoundingClientRect(),send=surface.querySelector('.composer-send-group').getBoundingClientRect(),
        more=surface.querySelector('.prompt-surface-more-button').getBoundingClientRect();
      return {view:mic.dataset.speech,id:mic.id,inside:rect.width>0&&rect.left>=box.left-1&&rect.right<=box.right+1,beside:send.left-rect.right>=-1&&send.left-rect.right<=12,
        afterMore:rect.left>=more.right-1,overflow:surface.scrollWidth>surface.clientWidth+1,
        outside:[...surface.querySelectorAll('*')].filter(element=>element.getBoundingClientRect().right>box.right+1).slice(0,4).map(element=>String(element.className?.baseVal??element.className).split(' ')[0]+':'+Math.round(element.getBoundingClientRect().right)),
        right:Math.round(box.right),editor:Math.round(surface.querySelector('.prompt-editor')?.getBoundingClientRect().right??0)}})()`);
    const assertMicrophone = async (where: string, view: string, index = 0) => {
      const seen = await microphone(index);
      assert.ok(seen && seen.view === view && seen.inside && seen.beside && seen.afterMore && !seen.overflow, `the microphone (${view}) beside Send at ${where}: ${JSON.stringify(seen)}`);
    };
    // A dictation started by the command of F9 (it presses #dictate-prompt of the window), then a download of the model:
    // the microphone stays beside Send in each state, in every pane.
    const speechStates = async (where: string, panes = 1) => {
      // The editor follows a resize of the window on its next layout.
      assert.equal(await wait("[...document.querySelectorAll('.prompt-surface')].every(surface=>surface.scrollWidth<=surface.clientWidth+1)"), true, `the surface settles at ${where}`);
      await evaluate("document.querySelector('#workspace-shell #dictate-prompt').click()");
      assert.equal(await wait("document.querySelector('#dictate-prompt')?.dataset.speech==='recording'"), true, `a dictation records at ${where}`);
      for (let index = 0; index < panes; index++) await assertMicrophone(where, index === 0 ? "recording" : "idle", index);
      await picture(`microphone-${where}-recording`);
      await evaluate("document.querySelector('#workspace-shell #dictate-prompt').click()");
      assert.equal(await wait("document.querySelector('#dictate-prompt')?.dataset.speech==='idle'"), true, `the dictation stops at ${where}`);
      await evaluate("fixture.speechHost.tell({state:'downloading',modelId:'parakeet-tdt-0.6b-v3',modelName:'Parakeet TDT 0.6b v3',receivedBytes:'0',totalBytes:'702545920',error:null})");
      assert.equal(await wait(`[...document.querySelectorAll('.speech-button')].length===${panes} && [...document.querySelectorAll('.speech-button')].every(mic=>mic.dataset.speech==='installing')`), true, `the download at ${where}`);
      for (let index = 0; index < panes; index++) await assertMicrophone(where, "installing", index);
      await evaluate("fixture.speechHost.tell({state:'done'})");
      assert.equal(await wait("[...document.querySelectorAll('.speech-button')].every(mic=>mic.dataset.speech==='idle')"), true, `the download ends at ${where}`);
    };

    await command("Page.enable");
    await command("Runtime.enable");
    // A user who already chose the microphone: a click dictates at once.
    await command("Page.addScriptToEvaluateOnNewDocument", { source: "window.fixturePermission={effort:'high',mode:null,status:'ok',calls:[]};"
      + "localStorage.setItem('codealta.desktop.speech.microphone.v1',JSON.stringify({device:null,confirmed:true}));" });
    await size(1600);
    await command("Page.navigate", { url: pathToFileURL(page).href });
    assert.equal(await wait("!!document.querySelector('.prompt-surface .context-usage-tokens') && !!document.querySelector('.workspace-chip-counts') && !!document.querySelector('.composer-plugin-status-item')"), true, exceptions.join("\n"));
    assert.equal(await wait("document.querySelectorAll('.provider-usage-gauge').length===2"), true, "both provider windows beside the context meter");
    // Archive in the `⋯` menu archives the session as the menu of the session in the Explorer does.
    const archive = "[...document.querySelectorAll('.prompt-surface-more-menu .bp6-button')].find(button=>button.textContent.trim()==='Archive')";
    assert.equal(await wait(`!!${archive} && !${archive}.disabled`), true);
    await evaluate(`${archive}.click()`);
    assert.equal(await evaluate("fixture.archives()"), 1);
    // The MCP chip opens the servers and tools of the session: what it has first, then every server; Escape closes it.
    await evaluate("document.querySelector('.composer-plugin-status-item').click()");
    assert.equal(await wait("!!document.querySelector('dialog.mcp-session-dialog[open] .mcp-session-tool')"), true, "the MCP window opens");
    const mcpWindow = () => evaluate(`(()=>{const dialog=document.querySelector('dialog.mcp-session-dialog[open]');return dialog?{
      servers:[...dialog.querySelectorAll('.mcp-session-server')].map(server=>server.getAttribute('aria-label')+':'+server.dataset.state),
      tools:[...dialog.querySelectorAll('.mcp-session-tool')].map(row=>row.querySelector('.mcp-session-tool-name code')?.textContent+':'+row.dataset.state+':'+(row.querySelector('.mcp-session-badge')?.textContent??'')),
      stats:[...dialog.querySelectorAll('.mcp-session-stat strong')].map(stat=>stat.textContent)}:null})()`);
    assert.deepEqual(await mcpWindow(), { servers: ["docs:active"], tools: ["fetch:active:Used", "search:active:Loaded"], stats: ["1/2", "2/3", "1"] });
    await picture("mcp-window");
    await evaluate("[...document.querySelectorAll('dialog.mcp-session-dialog .bp6-segmented-control button')].find(button=>button.textContent==='All servers').click()");
    assert.equal(await wait("document.querySelectorAll('dialog.mcp-session-dialog .mcp-session-server').length===2"), true, "every server is shown");
    assert.deepEqual((await mcpWindow())?.servers, ["docs:active", "web:available"]);
    await evaluate("document.querySelector('.mcp-session-tool-header').click(); fixture.useSearch()");
    assert.equal(await wait("document.querySelectorAll('.mcp-session-tool[data-used]').length===2"), true, "focus refreshes usage");
    assert.deepEqual((await mcpWindow())?.servers, ["docs:active", "web:available"], "refresh keeps All servers");
    assert.equal(await evaluate("document.querySelector('.mcp-session-tool-header').getAttribute('aria-expanded')"), "true", "refresh keeps the tool open");
    await evaluate("document.querySelector('dialog.mcp-session-dialog').dispatchEvent(new KeyboardEvent('keydown',{key:'Escape',bubbles:true}))");
    assert.equal(await wait("!document.querySelector('dialog.mcp-session-dialog')"), true, "Escape closes the MCP window");

    // The merged browser split button sits right beside the Workspace chip: idle shows Launch tooltip and dropdown; active shows dot, tab summary and selected browser.
    assert.equal(await wait("!!document.querySelector('.composer-browser-split[data-split=\"true\"]')"), true, "the combined browser split button renders");
    const idleBrowser = await evaluate(`(()=>{const split=document.querySelector('.composer-browser-split'),main=split.querySelector('.composer-browser-button'),caret=split.querySelector('.composer-browser-caret');
      return {label:main.getAttribute('aria-label'),title:main.title,dot:!!main.querySelector('.composer-plugin-status-dot'),caretLabel:caret.getAttribute('aria-label'),
        inside:split.getBoundingClientRect().right<=document.querySelector('.prompt-surface').getBoundingClientRect().right+1}})()`);
    assert.deepEqual(idleBrowser, { label: "Launch CodeAlta (built-in)", title: "Launch CodeAlta (built-in)", dot: false, caretLabel: "Choose browser", inside: true });
    await evaluate("document.querySelector('.composer-browser-button').click()");
    assert.deepEqual(await evaluate("fixture.browserCalls()"), [{ commandId: "builtin:browser/command:browser-open", sessionId: "fixture-session", argument: null }]);
    // Opening the dropdown shows all browsers with the default marked, and choosing Chrome launches Chrome.
    await evaluate("document.querySelector('.composer-browser-caret').click()");
    assert.equal(await wait("document.querySelectorAll('.composer-browser-popover .bp6-menu-item').length===4"), true, "the browser menu opens");
    const idleMenu = await evaluate(`[...document.querySelectorAll('.composer-browser-popover .bp6-menu-item')].map(item=>({
      text:item.querySelector('.bp6-text-overflow-ellipsis')?.textContent,selected:item.classList.contains('bp6-selected')||item.closest('[aria-selected]')?.getAttribute('aria-selected')==='true',
      label:item.querySelector('.bp6-menu-item-label')?.textContent??null}))`);
    assert.deepEqual(idleMenu, [
      { text: "CodeAlta (built-in)", selected: true, label: "Default" },
      { text: "Google Chrome", selected: false, label: null },
      { text: "Microsoft Edge", selected: false, label: null },
      { text: "Firefox", selected: false, label: null },
    ]);
    await evaluate("[...document.querySelectorAll('.composer-browser-popover .bp6-menu-item')].find(item=>item.textContent.includes('Google Chrome')).click()");
    assert.equal(await wait("!document.querySelector('.composer-browser-popover .bp6-menu-item')"), true, "selecting a browser closes the menu");
    assert.deepEqual(await evaluate("fixture.browserCalls()"), [
      { commandId: "builtin:browser/command:browser-open", sessionId: "fixture-session", argument: null },
      { commandId: "builtin:browser/command:browser-open", sessionId: "fixture-session", argument: "chrome" },
    ]);
    // Once Chrome is active with 2 tabs, the split button shows a status dot and Chrome's state in the tooltip and dropdown.
    await evaluate(`fixture.setBrowser({ commandId: 'builtin:browser/command:browser-open', activeBrowserId: 'chrome', activeBrowserName: 'Chrome',
      defaultBrowserId: 'codealta', defaultBrowserName: 'CodeAlta (built-in)', profile: 'isolated', isOpen: true, pageCount: 2, tone: 'info', sandboxed: false,
      browsers: [{ id: 'codealta', name: 'CodeAlta (built-in)', builtIn: true }, { id: 'chrome', name: 'Google Chrome', builtIn: false },
        { id: 'edge', name: 'Microsoft Edge', builtIn: false }, { id: 'firefox', name: 'Firefox', builtIn: false }] })`);
    assert.equal(await wait("document.querySelector('.composer-browser-split')?.dataset.active==='true'"), true, "active browser state updates");
    const activeBrowser = await evaluate(`(()=>{const main=document.querySelector('.composer-browser-button');
      return {label:main.getAttribute('aria-label'),title:main.title,tone:main.dataset.tone,dot:!!main.querySelector('.composer-plugin-status-dot')}})()`);
    assert.deepEqual(activeBrowser, { label: "Browser: Chrome · isolated · 2 tabs", title: "Browser: Chrome · isolated · 2 tabs\nBring Chrome to the front", tone: "info", dot: true });
    const press = async (key: string, windowsVirtualKeyCode: number, code = key) => {
      for (const type of ["keyDown", "keyUp"]) await command("Input.dispatchKeyEvent", { type, key, code, windowsVirtualKeyCode });
    };
    await evaluate("document.querySelector('.composer-browser-button').focus()");
    await press("Tab", 9);
    assert.equal(await evaluate("document.activeElement?.classList.contains('composer-browser-caret')"), true);
    await press(" ", 32, "Space");
    assert.equal(await wait("document.querySelectorAll('.composer-browser-popover .bp6-menu-item').length===4"), true, "Space opens the active browser menu");
    const activeMenu = await evaluate(`[...document.querySelectorAll('.composer-browser-popover .bp6-menu-item')].map(item=>({
      text:item.querySelector('.bp6-text-overflow-ellipsis')?.textContent,selected:item.classList.contains('bp6-selected')||item.closest('[aria-selected]')?.getAttribute('aria-selected')==='true',
      label:item.querySelector('.bp6-menu-item-label')?.textContent??null}))`);
    assert.deepEqual(activeMenu, [
      { text: "CodeAlta (built-in)", selected: false, label: null },
      { text: "Google Chrome", selected: true, label: "2 tabs" },
      { text: "Microsoft Edge", selected: false, label: null },
      { text: "Firefox", selected: false, label: null },
    ]);
    await picture("browser-menu-active-dark");
    assert.equal(await evaluate("document.querySelector('.composer-browser-popover .bp6-menu').role"), "listbox");
    assert.equal(await wait("document.activeElement?.closest('[role=option]')?.getAttribute('aria-selected')==='true'"), true, "focus starts on the active browser");
    await press("ArrowDown", 40);
    assert.equal(await evaluate("document.activeElement?.textContent"), "Microsoft Edge");
    await press("Escape", 27);
    assert.equal(await wait("!document.querySelector('.composer-browser-popover .bp6-menu-item')"), true, "Escape closes the browser menu");
    assert.equal(await wait("document.activeElement?.classList.contains('composer-browser-caret')"), true, "focus returns to the caret");
    await press("ArrowDown", 40);
    assert.equal(await wait("document.activeElement?.closest('[role=option]')?.getAttribute('aria-selected')==='true'"), true);
    await press("Enter", 13);
    assert.equal(await wait("!document.querySelector('.composer-browser-popover .bp6-menu-item')"), true);
    assert.deepEqual(await evaluate("fixture.browserCalls().map(call=>call.argument)"), [null, "chrome", "chrome"], "choosing the active browser names it exactly once");

    await evaluate("fixture.subAgents(3, 1)");
    // While parent is idle with active sub-agents, no turn Stop button is shown, and SubAgentsChip offers Stop all sub-agents…
    assert.equal(await wait("!!document.querySelector('.sub-agents-chip')"), true);
    assert.equal(await evaluate("!!document.querySelector('[aria-label=\"Cancel observed run\"]')"), false, "Idle parent has no turn Stop button.");
    await evaluate("document.querySelector('.sub-agents-chip').click()");
    assert.equal(await wait("!!document.querySelector('.sub-agents-footer button')"), true);
    assert.equal(await evaluate("document.querySelector('.sub-agents-footer button').textContent.trim()"), "Stop all sub-agents…");
    await evaluate("document.querySelector('.sub-agents-footer button').click()");
    assert.equal(await wait("!!document.querySelector('.sub-agents-confirm')"), true);
    assert.equal(await evaluate("document.querySelector('.sub-agents-confirm strong').textContent"), "Stop 3 sub-agents?");
    assert.equal(await evaluate("document.querySelector('.sub-agents-confirm input[type=checkbox]')"), null, "Idle parent has no Also stop this session checkbox.");
    assert.equal(await wait("document.activeElement?.textContent?.trim()==='Cancel'"), true, "Cancel is focused by default.");
    // Escape leaves the question for the list, with the focus back on the action; a second Escape closes the popover.
    await press("Escape", 27);
    assert.equal(await wait("!document.querySelector('.sub-agents-confirm') && !!document.querySelector('.sub-agents-footer button')"), true, "Escape goes back to the list.");
    assert.equal(await wait("document.activeElement===document.querySelector('.sub-agents-footer button')"), true, "The Stop action takes the focus back.");
    await press("Escape", 27);
    assert.equal(await wait("!document.querySelector('.sub-agents-list')"), true, "Escape closes the list.");
    assert.deepEqual(await evaluate("fixture.stopSubAgentCalls()"), []);
    await evaluate("document.querySelector('.sub-agents-chip').click()");
    assert.equal(await wait("!!document.querySelector('.sub-agents-footer button')"), true);
    await evaluate("document.querySelector('.sub-agents-footer button').click()");
    assert.equal(await wait("!!document.querySelector('.sub-agents-confirm')"), true);
    await evaluate("[...document.querySelectorAll('.sub-agents-confirm button')].find(b=>b.textContent.trim()==='Stop all').click()");
    assert.equal(await wait("!document.querySelector('.sub-agents-chip')"), true, "Chip hides once sub-agents stop.");
    assert.deepEqual(await evaluate("fixture.stopSubAgentCalls()"), [false]);

    // While parent IS running with active sub-agents, confirmation offers 'Also stop this session' checked by default.
    await evaluate("fixture.startRun(); fixture.subAgents(2, 0)");
    assert.equal(await wait("!!document.querySelector('.sub-agents-chip') && !!document.querySelector('[aria-label=\"Cancel observed run\"]')"), true);
    await evaluate("document.querySelector('.sub-agents-chip').click()");
    assert.equal(await wait("!!document.querySelector('.sub-agents-footer button')"), true);
    await evaluate("document.querySelector('.sub-agents-footer button').click()");
    assert.equal(await wait("!!document.querySelector('.sub-agents-confirm input[type=checkbox]')"), true);
    assert.equal(await evaluate("document.querySelector('.sub-agents-confirm input[type=checkbox]').checked"), true, "Also stop this session is checked by default while parent runs.");
    await evaluate("[...document.querySelectorAll('.sub-agents-confirm button')].find(b=>b.textContent.trim()==='Stop all').click()");
    assert.equal(await wait("!document.querySelector('.sub-agents-chip')"), true);
    assert.deepEqual(await evaluate("fixture.stopSubAgentCalls()"), [false, true]);

    // Completing a turn and its children while the user confirms must not leave a stale Stop action.
    await evaluate("fixture.startRun(); fixture.subAgents(2, 0)");
    assert.equal(await wait("!!document.querySelector('.sub-agents-chip')"), true);
    await evaluate("document.querySelector('.sub-agents-chip').click()");
    assert.equal(await wait("!!document.querySelector('.sub-agents-footer button')"), true);
    await evaluate("document.querySelector('.sub-agents-footer button').click()");
    assert.equal(await wait("!!document.querySelector('.sub-agents-confirm input')"), true);
    await evaluate("fixture.idle(); fixture.subAgents(1, 0)");
    assert.equal(await wait("document.querySelector('.sub-agents-confirm strong')?.textContent === 'Stop 1 sub-agent?' && !document.querySelector('.sub-agents-confirm input')"), true);
    await evaluate("fixture.subAgents(0, 0)");
    assert.equal(await wait("!document.querySelector('.sub-agents-confirm')"), true);
    assert.deepEqual(await evaluate("fixture.stopSubAgentCalls()"), [false, true]);

    await evaluate("fixture.idle(); fixture.subAgents(3, 1)");
    assert.equal(await wait("!document.querySelector('[aria-label=\"Cancel observed run\"]') && !!document.querySelector('.sub-agents-chip')"), true);

    const widths = [[1600, "wide"], [1200, "wide"], [900, "medium"], [600, "narrow"], [420, "tiny"]] as const;
    for (const running of [false, true]) {
      if (running) { await evaluate("fixture.startRun(); fixture.background(['running','running'])"); }
      for (const [width, density] of widths) {
        await size(width);
        for (const name of ["dark", "light"] as const) {
          await theme(name);
          assert.equal(await wait(`document.querySelector('.prompt-surface')?.dataset.density==='${density}'`
            + (running ? " && !!document.querySelector('[aria-label=\"Cancel observed run\"]') && !!document.querySelector('.background-tasks-status')" : "")), true, `${width}px is ${density}`);
          const seen = await measure();
          const where = `${width}px ${name} ${running ? "running" : "idle"}: ${JSON.stringify(seen)}`;
          assert.ok(seen.top <= 34 && seen.bottom <= 38, `one row above and one below the editor at ${where}`);
          assert.equal(seen.overflow, false, `nothing overflows at ${where}`);
          assert.equal(seen.chipPartOverflow, false, `no workspace chip action or diff count overflows its segment at ${where}`);
          assert.equal(seen.apart, true, `the Agent chip does not cover the meters at ${where}`);
          assert.equal(seen.tokens, "563k/1M", `the tokens of the context are always shown at ${where}`);
          assert.equal(seen.speed, running && (density === "wide" || density === "medium") ? "≈42.5 tok/s" : null, `live rate beside the context at ${where}`);
          assertUsage(seen, ["5 h", "1 wk"], ["35%", "70%"], where);
          assert.equal(seen.cache, "37m", `the prompt cache countdown is shown at ${where}`);
          // Where room is short the warning stays, without the time left.
          assert.equal(seen.signIn, density === "narrow" || density === "tiny" ? "icon" : "2d", `the end of the sign-in is shown at ${where}`);
          assert.ok(seen.workspace && seen.browser && seen.mcp && seen.agent && seen.more, `the chips and the menu are shown at ${where}`);
          assert.equal(running ? seen.stop : seen.send, true, `the main action is shown at ${where}`);
          if (running) assert.equal(seen.jobs, true, `the background jobs are shown at ${where}`);
          // Where the label of the tasks gives way, their glyph stands beside the count.
          if (running) assert.equal(seen.glyph, density === "narrow" || density === "tiny", `the glyph of the tasks at ${where}`);
          // The logo of the provider before its name and the one of the model before its own; the logo of the provider goes
          // with its name. The model name is the part kept longest, the reasoning gives way first.
          assert.deepEqual(seen.logos, seen.provider === "whole" ? ["claudecode", "claude"] : ["claude"], `the logos of the Agent chip at ${where}`);
          assert.notEqual(seen.model, "hidden", `the model name is shown at ${where}`);
          if (seen.model === "cut") assert.equal(seen.reasoning, 0, `the reasoning gives way before the model name at ${where}`);
          // The provider, by the name Settings gives it, before the model: whole where there is room, gone on the tiniest
          // surface, and never cut with the model name; the tooltip names it at every width.
          assert.equal(seen.providerText, "Claude Business", `the provider is named by its display name at ${where}`);
          if (width >= 1200) assert.equal(seen.provider, "whole", `the provider is shown at ${where}`);
          if (density === "tiny") assert.equal(seen.provider, "hidden", `the provider gives way on the tiniest surface at ${where}`);
          assert.notEqual(seen.provider, "cut", `the provider is whole or gone at ${where}`);
          // The agent prompt goes before the provider: its icon stays until the tiniest surface.
          assert.equal(seen.agentIcon, density !== "tiny", `the icon of the agent prompt at ${where}`);
          if (seen.model === "cut") assert.equal(seen.provider, "hidden", `the provider gives way before the model name at ${where}`);
          assert.ok(seen.chipTitle.split("\n").includes("Provider: Claude Business"), `the tooltip names the provider at ${where}`);
          // The sub-agents stay in the bar until the surface is tiny; then the `⋯` menu holds them and keeps a mark.
          assert.equal(seen.subAgents, density !== "tiny", `the sub-agents are in the bar at ${where}`);
          assert.equal(seen.folded, density === "tiny", `the sub-agents fold into the menu at ${where}`);
          assert.equal(seen.mark, "2", `the menu shows the active reminders at ${where}`);
          await assertMicrophone(where, "idle");
          assert.equal((await microphone())!.id, "dictate-prompt");
          await picture(`surface-${width}-${name}-${running ? "running" : "idle"}`);
          if (!running) await picture(`agent-chip-${width}-${name}`, ".prompt-surface .composer-toolbar");
        }
      }
    }

    // Folded into the `⋯` menu of the tiniest surface, the sub-agents keep the menu open while their popover is used,
    // and their popover is placed against the chip in the menu, not against a menu that closed under it.
    await theme("dark");
    // The panes are drawn again: the chip sees the run the loop started.
    await evaluate("fixture.subAgents(3, 1)");
    await evaluate("document.querySelector('.prompt-surface-more-button').click()");
    assert.equal(await wait("!!document.querySelector('.prompt-surface-more[open] .prompt-surface-folded .sub-agents-chip')"), true);
    await evaluate("document.querySelector('.prompt-surface-folded .sub-agents-chip').click()");
    assert.equal(await wait("!!document.querySelector('.sub-agents-footer button') && !!document.querySelector('.prompt-surface-more[open]')"), true, "the folded sub-agents open their popover and keep the menu");
    // Measured once the popover has finished appearing: it no longer moves between two looks.
    assert.equal(await wait("(()=>{const list=document.querySelector('.sub-agents-list');if(!list)return false;const rect=list.getBoundingClientRect();"
      + "const key=[rect.left,rect.top,rect.width,rect.height].join();const same=window.__subAgentsRect===key;window.__subAgentsRect=key;"
      + "return same&&!list.closest('.bp6-popover-enter, .bp6-popover-enter-active, .bp6-popover-appear, .bp6-popover-appear-active')})()"), true);
    const folded = await evaluate(`(()=>{const list=document.querySelector('.sub-agents-list').getBoundingClientRect(),chip=document.querySelector('.prompt-surface-folded .sub-agents-chip').getBoundingClientRect();
      return {inside:list.left>=0&&list.top>=0&&list.right<=innerWidth&&list.bottom<=innerHeight,beside:Math.abs(list.bottom-chip.top)<=24||Math.abs(list.top-chip.bottom)<=24||Math.abs(list.right-chip.left)<=24||Math.abs(list.left-chip.right)<=24}})()`);
    assert.deepEqual(folded, { inside: true, beside: true }, "the popover of the folded sub-agents is placed against the chip");
    await evaluate("document.querySelector('.sub-agents-footer button').click()");
    assert.equal(await wait("!!document.querySelector('.sub-agents-confirm input[type=checkbox]')"), true);
    // The session itself goes on: only its sub-agents stop.
    await evaluate("document.querySelector('.sub-agents-confirm input[type=checkbox]').click()");
    assert.equal(await wait("!document.querySelector('.sub-agents-confirm input[type=checkbox]').checked"), true);
    await evaluate("[...document.querySelectorAll('.sub-agents-confirm button')].find(b=>b.textContent.trim()==='Stop all').click()");
    const stoppedFolded = await wait("!document.querySelector('.sub-agents-chip') && !!document.querySelector('.prompt-surface-more[open]') && !!document.querySelector('[aria-label=\"Cancel observed run\"]')");
    if (!stoppedFolded) assert.fail("the sub-agents stop, the menu stays, the session runs on: " + await evaluate("JSON.stringify({chip:!!document.querySelector('.sub-agents-chip'),menu:!!document.querySelector('.prompt-surface-more[open]'),"
      + "stop:!!document.querySelector('[aria-label=\"Cancel observed run\"]'),confirm:!!document.querySelector('.sub-agents-confirm'),error:document.querySelector('.sub-agents-confirm .confirm-error')?.textContent??null,calls:fixture.stopSubAgentCalls()})"));
    assert.deepEqual(await evaluate("fixture.stopSubAgentCalls()"), [false, true, false]);
    await evaluate("document.body.dispatchEvent(new PointerEvent('pointerdown',{bubbles:true}))");
    assert.equal(await wait("!document.querySelector('.prompt-surface-more[open]')"), true);
    await evaluate("fixture.subAgents(3, 1)");

    // A split view: two panes of a 1200-px window are narrow, and each keeps its rows.
    await size(1200); await theme("dark");
    await evaluate("fixture.split(true)");
    assert.equal(await wait("document.querySelectorAll('.prompt-surface').length===2 && [...document.querySelectorAll('.prompt-surface')].every(surface=>surface.dataset.density==='narrow')"), true);
    for (const index of [0, 1]) {
      const seen = await measure(index);
      assert.ok(seen.top <= 34 && seen.bottom <= 38 && !seen.overflow && seen.tokens === "563k/1M", `split pane ${index}: ${JSON.stringify(seen)}`);
    }
    await picture("surface-1200-split");
    // Panes of about 395 px, as two of an 860-px window: the microphone of each stays beside its Send.
    await size(860);
    assert.equal(await wait("[...document.querySelectorAll('.prompt-surface')].every(surface=>surface.dataset.density==='tiny')"), true);
    for (const index of [0, 1]) {
      const seen = await measure(index);
      assert.ok(seen.width >= 380 && seen.width <= 400 && seen.top <= 34 && seen.bottom <= 38 && !seen.overflow, `split pane ${index} at 860: ${JSON.stringify(seen)}`);
      await assertMicrophone(`split pane ${index}`, "idle", index);
    }
    // Only the composer in front answers F9.
    assert.deepEqual(await evaluate("[...document.querySelectorAll('.speech-button')].map(mic=>mic.id)"), ["dictate-prompt", "dictate-prompt-fixture-session-2"]);
    await speechStates("split-860", 2);
    await evaluate("fixture.split(false)");
    // The states of the microphone at the widths of a window, in both themes.
    for (const width of [1600, 900, 600, 420]) {
      await size(width);
      for (const name of ["dark", "light"] as const) { await theme(name); await speechStates(`${width}-${name}`); }
    }
    await theme("dark");

    // The `⋯` menu opens against the window, inside it, with the controls used less often and their shortcuts.
    await size(900);
    await evaluate("document.querySelector('.prompt-surface-more-button').click()");
    assert.equal(await wait("!!document.querySelector('.prompt-surface-more[open]')"), true);
    await picture("menu-900-dark");
    const menu = await evaluate(`(()=>{const rect=document.querySelector('.prompt-surface-more-menu').getBoundingClientRect();
      return {inside:rect.left>=0&&rect.top>=0&&rect.right<=innerWidth&&rect.bottom<=innerHeight&&rect.height>0,rect:[rect.left,rect.top,rect.right,rect.bottom,innerWidth,innerHeight],
        items:[...document.querySelectorAll('.prompt-surface-more-menu .bp6-button')].map(button=>button.querySelector('.bp6-button-text')?.textContent?.trim()).filter(Boolean)}})()`);
    assert.equal(menu.inside, true, JSON.stringify(menu));
    for (const item of ["Reminders", "Steer the running turn", "Compact the conversation", "Expand prompt editor"])
      assert.ok(menu.items.some((text: string) => text.startsWith(item)), `the menu has ${item}: ${JSON.stringify(menu.items)}`);
    // A press outside closes it; Escape too.
    await evaluate("document.body.dispatchEvent(new PointerEvent('pointerdown',{bubbles:true}))");
    assert.equal(await wait("!document.querySelector('.prompt-surface-more[open]')"), true);
    // While the session works, Archive waits for it to be idle.
    assert.equal(await evaluate(`${archive}?.disabled`), true);

    // A session in a worktree says so: the word where there is room, the tone of worktrees, and a tooltip with the project and the branch.
    await size(1600);
    const marker = `(()=>{const part=document.querySelector('.workspace-chip-place');const kind=part.querySelector('.workspace-chip-kind');
      return {worktree:part.dataset.worktree,kind:kind&&kind.getBoundingClientRect().width>0?kind.textContent:null,label:part.getAttribute('aria-label'),title:part.title,
        tinted:getComputedStyle(part).backgroundColor!=='rgba(0, 0, 0, 0)'}})()`;
    assert.equal(await wait("!!document.querySelector('.workspace-chip-changes .workspace-chip-counts') && document.querySelector('.prompt-surface')?.dataset.density==='wide'"), true);
    assert.deepEqual(await evaluate(marker), { worktree: "yes", kind: "Worktree", label: "Works in the worktree mellow-chisel-pz93 of CodeAlta",
      title: "Works in the worktree mellow-chisel-pz93 of CodeAlta\nBranch alta/mellow-chisel-pz93\nC:\\Users\\alexa\\.alta\\worktrees\\codealta\\mellow-chisel-pz93", tinted: true });
    // A narrower surface keeps the tone and the icon, without the word.
    await size(900);
    assert.equal(await wait("document.querySelector('.prompt-surface')?.dataset.density==='medium'"), true);
    assert.equal((await evaluate(marker)).kind, null);
    await size(1600);

    // The counts of the changes open them in one press, and the code editor has its button beside the terminal.
    const chipChanges = await evaluate("(()=>{const part=document.querySelector('.workspace-chip-changes');return {tag:part.tagName,label:part.getAttribute('aria-label'),counts:part.querySelector('.workspace-chip-counts').textContent}})()");
    assert.deepEqual(chipChanges, { tag: "BUTTON", label: "View changes: +94 −32", counts: "+94−32" });
    await evaluate("document.querySelector('.workspace-chip-changes').click()");
    assert.equal(await evaluate("fixture.changesShown()"), 1);
    assert.equal(await wait("!document.querySelector('.workspace-popover')"), true);
    await evaluate("document.querySelector('.workspace-chip-editor').click()");
    assert.equal(await evaluate("fixture.editorsOpened()"), 1);
    assert.deepEqual(await evaluate("[...document.querySelectorAll('.workspace-chip .workspace-chip-part')].map(part=>part.classList[1])"),
      ["workspace-chip-project", "workspace-chip-place", "workspace-chip-changes", "workspace-chip-editor", "workspace-chip-terminal"]);

    // The Workspace chip opens what it is: project, worktree, branch, changes, path, and the ways to the changes and a terminal.
    await evaluate("document.querySelector('.workspace-chip-project').click()");
    assert.equal(await wait("!!document.querySelector('.workspace-popover')"), true);
    const workspace = await evaluate(`(()=>{const popover=document.querySelector('.workspace-popover');return {text:popover.textContent,
      buttons:[...popover.querySelectorAll('footer .bp6-button')].map(button=>button.textContent.trim())}})()`);
    for (const fact of ["CodeAlta", "mellow-chisel-pz93", "alta/mellow-chisel-pz93", "+94", "−32", "C:\\Users\\alexa\\.alta\\worktrees\\codealta\\mellow-chisel-pz93"])
      assert.ok(workspace.text.includes(fact), `the Workspace popover says ${fact}: ${workspace.text}`);
    assert.deepEqual(workspace.buttons, ["View changes", "Open editor", "Open terminal", "Change worktree…"]);
    // Beside the path, the editor the user chose (with its logo) and the file manager open the folder of the session.
    assert.equal(await wait("!!document.querySelector('.workspace-path [aria-label=\"Open in Visual Studio Code\"] [data-brand=\"vscode\"]')"), true);
    assert.equal(await evaluate("!!document.querySelector('.workspace-path [aria-label=\"Open in File Explorer\"]')"), true);
    await picture("workspace-1600-dark");
    await evaluate("document.querySelector('.workspace-path [aria-label=\"Open in Visual Studio Code\"]').click()");
    assert.equal(await wait("!document.querySelector('.workspace-popover')"), true);
    assert.deepEqual(await evaluate("fixture.opened()"), ["editor project-1 fixture-session"]);

    // The session goes on in another checkout of the repository: the folder of the project or another worktree, not the one it works in.
    await evaluate("document.querySelector('.workspace-chip-project').click()");
    assert.equal(await wait("!!document.querySelector('.workspace-popover')"), true);
    await evaluate("[...document.querySelectorAll('.workspace-popover footer .bp6-button')].find(button=>button.textContent.trim()==='Change worktree…').click()");
    assert.equal(await wait("document.querySelectorAll('.session-folder-choice select option').length===4"), true, exceptions.join("\n"));
    const chosen = `(()=>{const form=document.querySelector('.session-folder-choice');return {options:[...form.querySelectorAll('select option')].map(option=>option.textContent),
      footer:!!document.querySelector('.workspace-popover > footer'),switchDisabled:[...form.querySelectorAll('footer .bp6-button')].find(button=>button.textContent.trim()==='Switch').disabled,
      working:!!form.querySelector('.session-folder-note'),overflow:form.scrollWidth>form.clientWidth+1}})()`;
    const options = ["Choose where the session works", "Project folder", "CodeAlta4 (feature/fleet)", "New worktree"];
    const select = `(()=>{const select=document.querySelector('.session-folder-choice select');select.value='C:\\\\code\\\\CodeAlta4';select.dispatchEvent(new Event('change',{bubbles:true}))})()`;
    // While the session works, it says so, and nothing can be switched.
    await evaluate(select);
    assert.deepEqual(await evaluate(chosen), { options, footer: false, switchDisabled: true, working: true, overflow: false });
    await picture("workspace-change-worktree-1600-dark");
    // Once it is idle, the checkout chosen is where it is sent.
    await evaluate("fixture.idle()");
    assert.equal(await wait("!document.querySelector('.session-folder-note')"), true);
    assert.deepEqual(await evaluate(chosen), { options, footer: false, switchDisabled: false, working: false, overflow: false });
    await evaluate("[...document.querySelectorAll('.session-folder-choice footer .bp6-button')].find(button=>button.textContent.trim()==='Switch').click()");
    // The popover closes once the session works elsewhere: what is typed next goes to the prompt.
    assert.equal(await wait("!document.querySelector('.session-folder-choice') && !document.querySelector('.workspace-popover')"), true);
    assert.deepEqual(await evaluate("fixture.folderSwitches()"), [{ kind: "worktree", folder: "C:\\code\\CodeAlta4" }]);

    // A new session shows where it will work in the chip itself, the folder of the project until a new worktree is chosen there.
    await evaluate("fixture.draft(true)");
    assert.equal(await wait("document.querySelectorAll('.provider-usage-gauge').length===2 && !!document.querySelector('#catalog-prompt')"), true, "check both windows while choosing a provider for a new session");
    const place = `(()=>{const part=document.querySelector('.workspace-chip-work-place');const name=part.querySelector('.workspace-chip-name');
      return {text:name.getBoundingClientRect().width>0?name.scrollWidth>name.clientWidth+1?'cut':name.textContent:null,label:part.getAttribute('aria-label'),title:part.title,worktree:part.dataset.worktree??null,
        tinted:getComputedStyle(part).backgroundColor!=='rgba(0, 0, 0, 0)',order:[...document.querySelectorAll('.workspace-chip .workspace-chip-part')].map(part=>part.classList[1])}})()`;
    assert.equal(await wait("!!document.querySelector('.workspace-chip-work-place') && !!document.querySelector('.workspace-chip-changes .workspace-chip-counts')"), true);
    assert.equal(await evaluate("!!document.querySelector('.composer-browser-split')"), false, "draft composers have no browser");
    assert.deepEqual(await evaluate(place), { text: "Project folder", label: "Where to work: Project folder", title: "The next session works in the folder of the project",
      worktree: null, tinted: false, order: ["workspace-chip-project", "workspace-chip-work-place", "workspace-chip-place", "workspace-chip-changes"] });
    // It opens the choice of 1.8: Work in, then for a worktree what it starts from and where it is created.
    await evaluate("document.querySelector('.workspace-chip-work-place').click()");
    assert.equal(await wait("!!document.querySelector('.work-place-form')"), true);
    await evaluate("[...document.querySelectorAll('.work-place-form button')].find(button=>button.textContent.trim()==='Worktree').click()");
    assert.equal(await wait("document.querySelector('.workspace-chip-work-place')?.dataset.worktree==='true' && document.querySelector('.work-place-folder code')?.textContent==='C:\\\\Users\\\\alexa\\\\.alta\\\\worktrees\\\\codealta'"), true);
    const form = await evaluate("document.querySelector('.work-place-form').textContent");
    for (const fact of ["Work in", "Start from", "Current commit (alta/mellow-chisel-pz93)", "Created in"]) assert.ok(form.includes(fact), `the choice says ${fact}: ${form}`);
    await picture("work-place-1600-dark");
    // The worktree is a new one unless one that exists is chosen: every checkout whose folder is there, but the one of the project.
    const worktreeSelect = "document.querySelector(\".work-place-form select[id$='-worktree']\")";
    assert.deepEqual(await evaluate(`[...${worktreeSelect}.options].map(option=>option.textContent)`), ["New worktree", "CodeAlta4 — Pair two machines over the fleet"]);
    await evaluate(`(()=>{const select=${worktreeSelect};select.value='C:\\\\code\\\\CodeAlta4';select.dispatchEvent(new Event('change',{bubbles:true}))})()`);
    assert.equal(await wait("document.querySelector('.workspace-chip-work-place .workspace-chip-name')?.textContent==='Worktree CodeAlta4'"), true);
    const joined = await evaluate("document.querySelector('.work-place-form').textContent");
    for (const fact of ["Session", "Pair two machines over the fleet", "Branch", "feature/fleet", "Folder", "C:\\code\\CodeAlta4"])
      assert.ok(joined.includes(fact), `the choice of a worktree that exists says ${fact}: ${joined}`);
    // The session stays inside the choice, however long its title.
    assert.equal(await evaluate("(()=>{const form=document.querySelector('.work-place-form').getBoundingClientRect();const link=document.querySelector('button.work-place-session').getBoundingClientRect();return link.width>0&&link.left>=form.left&&link.right<=form.right})()"), true);
    for (const fact of ["Start from", "Created in"]) assert.ok(!joined.includes(fact), `a worktree that exists is not made: ${joined}`);
    assert.deepEqual(await evaluate(place), { text: "Worktree CodeAlta4", label: "Where to work: Worktree CodeAlta4", title: "The next session works in the worktree CodeAlta4\nC:\\code\\CodeAlta4",
      worktree: "true", tinted: true, order: ["workspace-chip-project", "workspace-chip-work-place", "workspace-chip-place", "workspace-chip-changes"] });
    await picture("work-place-existing-1600-dark");
    // The session the worktree was made for is one press away: the choice closes, and the place stays chosen.
    await evaluate("document.querySelector('button.work-place-session').click()");
    assert.equal(await wait("!document.querySelector('.work-place-form')"), true);
    assert.deepEqual(await evaluate("fixture.sessionsOpened()"), ["fleet-session"]);
    await evaluate("document.querySelector('.workspace-chip-work-place').click()");
    assert.equal(await wait("!!document.querySelector(\".work-place-form select[id$='-worktree']\")"), true);
    await evaluate(`(()=>{const select=${worktreeSelect};select.value='';select.dispatchEvent(new Event('change',{bubbles:true}))})()`);
    assert.equal(await wait("document.querySelector('.workspace-chip-work-place .workspace-chip-name')?.textContent==='New worktree'"), true);
    await evaluate("document.querySelector('.workspace-chip-work-place').click()");
    assert.equal(await wait("!document.querySelector('.work-place-form')"), true);
    assert.deepEqual(await evaluate(place), { text: "New worktree", label: "Where to work: New worktree", title: "The next session works in a new git worktree",
      worktree: "true", tinted: true, order: ["workspace-chip-project", "workspace-chip-work-place", "workspace-chip-place", "workspace-chip-changes"] });
    // The choice stays in the bar at every width: in words down to a narrow surface, as its icon on the tiniest.
    for (const [width, density] of widths) {
      await size(width);
      assert.equal(await wait(`document.querySelector('.prompt-surface')?.dataset.density==='${density}'`), true);
      const seen = await measure();
      assert.ok(seen.top <= 34 && !seen.overflow && seen.workspace, `the chip of a new session fits at ${width}px: ${JSON.stringify(seen)}`);
      // The Agent chip of a new session names its provider as the one of a session does.
      assert.equal(seen.providerText, "Claude Code");
      // Its model has no logo of its own: the one of the provider is drawn once, and stays when the name of the provider goes.
      assert.deepEqual(seen.logos, ["claudecode"], `one logo for a model without its own at ${width}px: ${JSON.stringify(seen)}`);
      if (width >= 1200) assert.equal(seen.provider, "whole", `the provider of a new session is shown at ${width}px: ${JSON.stringify(seen)}`);
      if (density === "tiny") assert.equal(seen.provider, "hidden", `the provider of a new session gives way at ${width}px: ${JSON.stringify(seen)}`);
      assert.notEqual(seen.provider, "cut", `the provider of a new session is whole or gone at ${width}px: ${JSON.stringify(seen)}`);
      if (seen.model === "cut") assert.equal(seen.provider, "hidden", `the provider gives way before the model name at ${width}px: ${JSON.stringify(seen)}`);
      assert.ok(seen.chipTitle.split("\n").includes("Provider: Claude Code"), `the tooltip of a new session names the provider at ${width}px`);
      const shown = await evaluate(place);
      assert.equal(shown.text, density === "tiny" ? null : "New worktree", `the place is said at ${width}px: ${JSON.stringify(shown)}`);
      assert.equal(await evaluate("(()=>{const surface=document.querySelector('.prompt-surface').getBoundingClientRect();const rect=document.querySelector('.workspace-chip-work-place').getBoundingClientRect();return rect.width>0&&rect.left>=surface.left&&rect.right<=surface.right})()"), true);
      // The composer of a new session has its microphone beside Start session, which F9 presses.
      await assertMicrophone(`new session ${width}px`, "idle");
      assert.equal((await microphone())!.id, "dictate-prompt");
      if (width !== 1200) await speechStates(`new-session-${width}`);
      await picture(`work-place-${width}-dark`);
    }
    await size(860); await evaluate("fixture.split(true)");
    assert.equal(await wait("document.querySelectorAll('.prompt-surface').length===2 && [...document.querySelectorAll('.prompt-surface')].every(surface=>surface.dataset.density==='tiny')"), true);
    for (const index of [0, 1]) await assertMicrophone(`new session split pane ${index}`, "idle", index);
    await speechStates("new-session-split-860", 2);
    await evaluate("fixture.split(false)");
    await evaluate("fixture.draft(false)");
    await size(1600);

    // The Agent chip opens its form, with the permission mode in it.
    await evaluate("document.querySelector('.composer-selection').click()");
    // Its permission mode is a select as wide as the selects of the other rows.
    assert.equal(await wait("!!document.querySelector('.composer-selection-form select#composer-permission-fixture-session')"), true);
    assert.equal(await evaluate(`(()=>{const width=selector=>Math.round(document.querySelector(selector).getBoundingClientRect().width);
      return width('#composer-permission-fixture-session')===width('#composer-agent-fixture-session')})()`), true);
    await picture("agent-1600-dark");

    // A model whose provider lists all its efforts and lists none (Haiku of Claude Code): the saved effort is not sent,
    // so the chip shows no reasoning and says why in its tooltip, and the form says the same in the place of a slider.
    await command("Page.addScriptToEvaluateOnNewDocument", { source: "window.fixtureNoReasoning=true;" });
    await command("Page.navigate", { url: pathToFileURL(page).href });
    assert.equal(await wait("!!document.querySelector('.prompt-surface .composer-selection-model-name')?.textContent.includes('Opus 5.5')"), true);
    const chip = await evaluate(`(()=>{const chip=document.querySelector('.composer-selection');return {text:chip.textContent,title:chip.title,
      reasoning:!!chip.querySelector('.composer-selection-reasoning')}})()`);
    assert.equal(chip.reasoning, false, JSON.stringify(chip));
    // Without the reasoning, no separator stands before the shield.
    assert.equal(await evaluate("getComputedStyle(document.querySelector('.composer-selection-permission'),'::before').content"), "none");
    assert.ok(chip.title.split("\n").includes("Opus 5.5 has no reasoning effort"), JSON.stringify(chip));
    await evaluate("document.querySelector('.composer-selection').click()");
    assert.equal(await wait("document.querySelector('.composer-selection-form .composer-reasoning-static[data-none]')?.textContent==='Opus 5.5 has no reasoning effort'"), true);
    assert.equal(await evaluate("!!document.querySelector('.composer-selection-form .composer-reasoning-slider')"), false);
    await picture("agent-no-reasoning-1600-dark");
    await press("Escape", 27);
    assert.equal(await wait("!document.querySelector('.composer-selection-form')"), true);

    // A provider with one window, then with none: a session mounted again reads its usage again.
    for (const [windows, periods, percents] of [[1, ["1 wk"], ["70%"]], [0, ["Usage"], []]] as [number, string[], string[]][]) {
      await size(1600);
      await evaluate(`window.fixtureUsageWindows=${windows}; fixture.draft(true)`);
      assert.equal(await wait("!!document.querySelector('#catalog-prompt')"), true);
      await evaluate("fixture.draft(false)");
      assert.equal(await wait(`!document.querySelector('#catalog-prompt') && !!document.querySelector('.context-usage-tokens') && document.querySelectorAll('.provider-usage-gauge').length===${windows}`), true, `a provider with ${windows} windows`);
      for (const [width, density] of widths) {
        await size(width);
        assert.equal(await wait(`document.querySelector('.prompt-surface')?.dataset.density==='${density}'`), true);
        for (const name of ["dark", "light"] as const) {
          await theme(name);
          const seen = await measure(), where = `${width}px ${name} with ${windows} windows: ${JSON.stringify(seen)}`;
          assertUsage(seen, periods, percents, where);
          assert.ok(seen.bottom <= 38 && !seen.overflow && seen.apart, `one row, nothing covered at ${where}`);
          await picture(`usage-${windows}-${width}-${name}`);
        }
      }
    }
    assert.deepEqual(exceptions, []);
  } finally {
    // Edge's launcher can exit while the browser it started goes on: the browser itself is asked to close.
    if (socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify({ id: 9999, method: "Browser.close" }));
    socket?.close(); await endBrowser(browser); await rm(root, { recursive: true, force: true, maxRetries: 8, retryDelay: 100 });
  }
});
