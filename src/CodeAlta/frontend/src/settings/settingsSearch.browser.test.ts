import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import { build } from "esbuild";
import { browserBaseArgs, browserExecutable, waitForBrowserPort } from "../browserTarget";
import { darkerStorageKey, themeStorageKey } from "../windowPreferences";
import { builtInSettings } from "./settingsCatalog";
import { devToolsAnswerLimit, pageWaitLimit, testLimit, testLimitRanOut } from "../testTime";

// The real window, with the Settings shell of the organization test: no host, so the settings the page keeps are the ones
// a search changes in place, and the pages show what they show without a host.
test("Settings search shows editable results, opens a setting with a glow, and Ctrl+P finds settings", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const root = await mkdtemp(join(tmpdir(), "codealta-settings-search-"));
  let browser: ReturnType<typeof spawn> | undefined, socket: WebSocket | undefined;
  try {
    await build({ entryPoints: [fileURLToPath(new URL("../main.tsx", import.meta.url))], outfile: join(root, "fixture.js"),
      bundle: true, platform: "browser", format: "iife", loader: { ".css": "empty", ".flf": "text", ".svg": "dataurl" },
      define: { "import.meta.env.VITE_DEMO_MODE": '"false"' }, plugins: [{ name: "isolated-settings", setup(bundle) {
        bundle.onResolve({ filter: /^#neoastra$/ }, () => ({ path: fileURLToPath(new URL("../settingsOrganization.neoastra.mount.ts", import.meta.url)) }));
        bundle.onResolve({ filter: /^monaco-editor\/.*\?worker$/ }, args => ({ path: args.path, namespace: "fixture-worker" }));
        bundle.onLoad({ filter: /.*/, namespace: "fixture-worker" }, () => ({ loader: "js", contents: "export default class extends Worker { constructor() { super(URL.createObjectURL(new Blob([''],{type:'text/javascript'}))); } }" }));
      } }] });
    await writeFile(join(root, "style.css"), (await Promise.all([
      "../../node_modules/@blueprintjs/core/lib/css/blueprint.css", "../../node_modules/flexlayout-react/style/light.css", "../style.css", "./settings.css",
    ].map(path => readFile(new URL(path, import.meta.url), "utf8")))).join("\n"));
    const page = join(root, "fixture.html");
    await writeFile(page, '<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="style.css"></head><body><div id="root"></div><script src="fixture.js"></script></body></html>');
    browser = spawn(browserExecutable!, [...browserBaseArgs, "--allow-file-access-from-files", `--user-data-dir=${join(root, "profile")}`,
      "--remote-debugging-port=0", "about:blank"], { stdio: ["ignore", "ignore", "pipe"], windowsHide: true });
    const port = await waitForBrowserPort(join(root, "profile"), browser);
    const pages = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json() as { type: string; webSocketDebuggerUrl: string }[];
    socket = new WebSocket(pages.find(tab => tab.type === "page")!.webSocketDebuggerUrl);
    await new Promise<void>((resolve, reject) => { socket!.addEventListener("open", () => resolve(), { once: true }); socket!.addEventListener("error", reject, { once: true }); });
    let sequence = 0;
    const command = (method: string, params: object = {}) => new Promise<Record<string, any>>((resolve, reject) => {
      const id = ++sequence, timer = setTimeout(() => reject(Error(testLimitRanOut(devToolsAnswerLimit, `the answer to ${method}`))), devToolsAnswerLimit);
      const reply = (event: MessageEvent) => {
        const message = JSON.parse(String(event.data)); if (message.id !== id) return;
        socket!.removeEventListener("message", reply); clearTimeout(timer);
        if (message.error) reject(Error(JSON.stringify(message.error))); else resolve(message.result ?? {});
      };
      socket!.addEventListener("message", reply); socket!.send(JSON.stringify({ id, method, params }));
    });
    const evaluate = async (expression: string) => {
      const value = await command("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
      assert.equal(value.exceptionDetails, undefined, JSON.stringify(value.exceptionDetails)); return value.result?.value;
    };
    const until = async (condition: string) => assert.equal(await evaluate(`new Promise(resolve=>{const end=Date.now()+${pageWaitLimit};const tick=()=>{
      if(${condition})resolve(true);else if(Date.now()>end)resolve(false);else setTimeout(tick,20)};tick()})`), true, condition);
    // The page handles the keys it was sent on its next frames, which a busy machine can draw after the call returned.
    const handled = () => evaluate(`new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))`);
    const type = async (text: string) => { for (const character of text) await command("Input.dispatchKeyEvent", { type: "char", text: character }); await handled(); };
    const key = (name: string, code: string, keyCode: number, modifiers = 0) => command("Input.dispatchKeyEvent", { type: "rawKeyDown", key: name, code, windowsVirtualKeyCode: keyCode, modifiers })
      .then(() => command("Input.dispatchKeyEvent", { type: "keyUp", key: name, code, windowsVirtualKeyCode: keyCode, modifiers })).then(handled);

    await command("Page.enable"); await command("Emulation.setFocusEmulationEnabled", { enabled: true });
    await command("Emulation.setDeviceMetricsOverride", { width: 1400, height: 950, deviceScaleFactor: 1, mobile: false });
    await command("Page.navigate", { url: pathToFileURL(page).href });
    await until("!!window.settingsOrganization && !!document.querySelector('button.activity-settings')");
    await evaluate(`localStorage.clear(); localStorage.setItem(${JSON.stringify(themeStorageKey)},'light'); localStorage.setItem(${JSON.stringify(darkerStorageKey)},'off');
      localStorage.setItem('settingsFixtureOwned','false')`);
    await command("Page.reload"); await until("!!window.settingsOrganization && !!document.querySelector('button.activity-settings')");

    // Settings opened by the user starts in its search.
    await evaluate("document.querySelector('button.activity-settings').click()");
    await until("document.activeElement?.closest('.settings-search-field') !== null && document.activeElement?.closest('.settings-search-field') !== undefined");

    // Every row with a control on these pages names a setting the catalog knows.
    const known = JSON.stringify(builtInSettings.map(entry => entry.id));
    for (const pageName of ["Appearance", "General", "Permissions", "Other tools", "Sessions"]) {
      await evaluate(`[...document.querySelectorAll('.settings-dialog-navigation button[data-settings-section]')].find(button=>button.textContent===${JSON.stringify(pageName)}).click()`);
      await until(`document.querySelector('.settings-dialog-content h1')?.textContent===${JSON.stringify(pageName)}`);
      if (pageName === "Other tools") {
        assert.equal(await evaluate("document.querySelectorAll('.settings-dialog-content [data-setting^=\"other_tools.\"]').length"), 10);
      }
      const untagged = await evaluate(`(()=>{const known=new Set(${known});return [...document.querySelectorAll('.settings-dialog-content .settings-field')]
        .filter(field=>field.querySelector('input,select,button'))
        .filter(field=>{const ids=(field.closest('[data-setting]')?.getAttribute('data-setting')??'').split(' ').filter(Boolean);return !ids.length||ids.some(id=>!known.has(id));})
        .map(field=>field.textContent.slice(0,60));})()`);
      assert.deepEqual(untagged, [], `fields of ${pageName} without a known setting`);
    }

    // Typing shows the matching settings of every page, editable where they are shown.
    await evaluate("document.querySelector('.settings-search-field input').focus()");
    await type("darker");
    await until("!!document.querySelector('.settings-search-results [data-setting-result=\"appearance.darker\"] .bp6-switch input')");
    assert.match(await evaluate("document.querySelector('.settings-search-results h1').textContent"), /results? for/);
    assert.equal(await evaluate("[...document.querySelectorAll('.settings-dialog-navigation button[data-settings-section=\"appearance\"] .settings-nav-count')].length"), 1);
    assert.equal(await evaluate("document.querySelector('.settings-dialog-navigation button[data-settings-section=\"providers\"]').hasAttribute('data-dimmed')"), true);
    await evaluate("document.querySelector('.settings-search-results [data-setting-result=\"appearance.darker\"] .bp6-switch input').click()");
    await until(`localStorage.getItem(${JSON.stringify(darkerStorageKey)})==='on'`);

    // Esc clears the search; Enter opens the first result on its page, where it glows.
    await evaluate("document.querySelector('.settings-search-field input').focus()");
    await key("Escape", "Escape", 27);
    await until("!document.querySelector('.settings-search-results') && !!document.querySelector('.settings-dialog')");
    await type("welcome page");
    await until("!!document.querySelector('.settings-search-results')");
    await key("Enter", "Enter", 13);
    await until("document.querySelector('.settings-dialog-content h1')?.textContent==='General'");
    await until("!!document.querySelector('.settings-dialog-content [data-glow]')");

    // A page with tabs opens on the tab of the setting: a click on a result of Memory that is on its Memories tab, Enter on one of its settings.
    const memoryPanel = "document.querySelector('.memory-settings .memory-panel')?.dataset.memoryPanel";
    await evaluate("document.querySelector('.settings-search-field input').focus()");
    await type("hygiene proposals");
    await until("!!document.querySelector('.settings-search-results [data-setting-result=\"memory.hygiene\"] button')");
    await evaluate("document.querySelector('.settings-search-results [data-setting-result=\"memory.hygiene\"] button').click()");
    await until(`document.querySelector('.settings-dialog-content h1')?.textContent==='Memory' && ${memoryPanel}==='memories'`);
    await until("document.querySelector('.memory-settings [data-glow]')?.getAttribute('data-setting')==='memory.hygiene'");
    assert.equal(await evaluate("document.querySelector('.memory-page-tabs [aria-selected=\"true\"]').dataset.memoryPageTab"), "memories");
    await evaluate("document.querySelector('.settings-search-field input').focus()");
    await type("trusted mcp servers");
    await until("document.querySelector('.settings-search-results .settings-search-row')?.getAttribute('data-setting-result')==='memory.trusted_mcp_servers'");
    await key("Enter", "Enter", 13);
    await until(`!document.querySelector('.settings-search-results') && document.querySelector('.settings-dialog-content h1')?.textContent==='Memory' && ${memoryPanel}==='settings'`);
    await until("document.querySelector('.memory-settings [data-glow]')?.getAttribute('data-setting')==='memory.trusted_mcp_servers'");

    // Ctrl+P finds a setting, and choosing it opens Settings on it.
    await evaluate("document.querySelector('button[aria-label=\"Close settings\"]').click()");
    await until("!document.querySelector('.settings-dialog')");
    await key("p", "KeyP", 80, 2);
    await until("!!document.getElementById('search-input')");
    await type("darker dark");
    await until("!!document.querySelector('.global-search-row[data-kind=\"setting\"]')");
    await evaluate("document.querySelector('.global-search-row[data-kind=\"setting\"]').click()");
    await until("document.querySelector('.settings-dialog-content h1')?.textContent==='Appearance'");
    await until("document.querySelector('.settings-dialog-content [data-glow]')?.getAttribute('data-setting')==='appearance.darker'");

    // With a host, the panel reads origins and validation from the bridge and refreshes after edits.
    await evaluate("localStorage.setItem('settingsFixtureOwned','true')");
    await command("Page.reload");
    await until("!!window.settingsOrganization && !!document.querySelector('button.activity-settings')");
    await evaluate("document.querySelector('button.activity-settings').click()");
    await until("!!document.querySelector('[data-settings-section=otherTools]')");
    await evaluate("document.querySelector('[data-settings-section=otherTools]').click()");
    const panel = "document.querySelector('.settings-dialog-content').textContent";
    await until(panel + ".includes('Environment variable: /custom/claude')");
    assert.match(await evaluate(panel), /Use an absolute path\./);
    assert.match(await evaluate(panel), /Default: \/home\/user\/\.agents/);
    const field = "document.querySelector('[data-setting=\"other_tools.claude.folder\"] input')";
    await until("!!" + field);
    await evaluate(field + ".focus()");
    await type("/missing");
    await key("Enter", "Enter", 13);
    await until(panel + ".includes('Custom setting: /missing') && " + panel + ".includes('Not found')");
    await evaluate("document.querySelector('[data-setting=\"other_tools.claude.folder\"] button').click()");
    await until(panel + ".includes('Environment variable: /custom/claude')");
  } finally {
    if (socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify({ id: 9999, method: "Browser.close" }));
    socket?.close(); browser?.kill(); await rm(root, { recursive: true, force: true, maxRetries: 8, retryDelay: 100 });
  }
});
