import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { readFileSync } from "node:fs";
import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import { build } from "esbuild";
import { browserBaseArgs, browserExecutable, endBrowser, waitForBrowserPort } from "../browserTarget";
import { devToolsAnswerLimit, pageWaitLimit, testLimit, testLimitRanOut } from "../testTime";

const edge = browserExecutable;

test("codealta:// deep link prefills new-session composer without sending, shows external-link banner, and confirms unknown folders", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  const root = await mkdtemp(join(tmpdir(), "codealta-deeplinks-"));
  let browser: ReturnType<typeof spawn> | undefined;
  let socket: WebSocket | undefined;
  try {
    await build({
      entryPoints: [fileURLToPath(new URL("../main.tsx", import.meta.url))],
      outfile: join(root, "fixture.js"),
      bundle: true,
      platform: "browser",
      format: "iife",
      loader: { ".css": "empty", ".flf": "text", ".svg": "dataurl" },
      define: { "import.meta.env.VITE_DEMO_MODE": '"false"' },
      plugins: [{
        name: "isolated-deeplinks",
        setup(bundle) {
          bundle.onResolve({ filter: /^#neoastra$/ }, () => ({ path: fileURLToPath(new URL("../spaces/spaces.neoastra.mount.ts", import.meta.url)) }));
          bundle.onResolve({ filter: /^monaco-editor\/.*\?worker$/ }, args => ({ path: args.path, namespace: "fixture-worker" }));
          bundle.onLoad({ filter: /.*/, namespace: "fixture-worker" }, async () => {
            const worker = await build({
              entryPoints: [fileURLToPath(new URL("../../node_modules/monaco-editor/esm/vs/editor/editor.worker.js", import.meta.url))],
              bundle: true,
              platform: "browser",
              format: "iife",
              write: false,
            });
            return {
              loader: "js",
              contents: `export default class extends Worker { constructor() {
                const url=URL.createObjectURL(new Blob([${JSON.stringify(worker.outputFiles[0].text)}],{type:"text/javascript"}));
                super(url); URL.revokeObjectURL(url);
              } }`,
            };
          });
        },
      }],
    });

    await writeFile(
      join(root, "style.css"),
      readFileSync(new URL("../../node_modules/flexlayout-react/style/light.css", import.meta.url), "utf8")
        + readFileSync(new URL("../style.css", import.meta.url), "utf8")
        + readFileSync(new URL("../editor/editor.css", import.meta.url), "utf8"),
    );
    const page = join(root, "fixture.html");
    await writeFile(page, '<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="style.css"></head><body><div id="root"></div><script src="fixture.js"></script></body></html>');

    browser = spawn(edge!, [...browserBaseArgs, "--allow-file-access-from-files",
      `--user-data-dir=${join(root, "profile")}`, "--remote-debugging-port=0", "about:blank"], { stdio: ["ignore", "ignore", "pipe"], windowsHide: true });
    const port = await waitForBrowserPort(join(root, "profile"), browser);
    const pages = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json() as { type?: string; webSocketDebuggerUrl?: string }[];
    const tab = pages.find(entry => entry.type === "page");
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
        socket!.removeEventListener("message", reply);
        clearTimeout(timer);
        value.error ? reject(new Error(JSON.stringify(value.error))) : resolve(value.result);
      };
      const timer = setTimeout(() => { socket!.removeEventListener("message", reply); reject(new Error(testLimitRanOut(devToolsAnswerLimit, `the answer to ${method}`))); }, devToolsAnswerLimit);
      socket!.addEventListener("message", reply);
      socket!.send(JSON.stringify({ id, method, params }));
    });

    const evaluate = async (expression: string) => {
      const value = await command("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
      assert.equal(value.exceptionDetails, undefined, JSON.stringify(value.exceptionDetails));
      return value.result?.value;
    };
    const wait = (condition: string) => evaluate(`new Promise(resolve=>{const end=Date.now()+${pageWaitLimit};const tick=()=>{if(${condition})resolve(true);else if(Date.now()>end)resolve({prompt:document.querySelector('#catalog-prompt .view-lines')?.textContent,banner:document.querySelector('.external-link-prompt-notice')?.textContent,dialog:document.querySelector('.deep-link-folder-dialog')?.textContent});else setTimeout(tick,20)};tick()})`);

    await command("Runtime.enable");
    await command("Page.enable");
    await command("Emulation.setFocusEmulationEnabled", { enabled: true });
    await command("Emulation.setDeviceMetricsOverride", { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false });
    await command("Page.navigate", { url: pathToFileURL(page).href });
    assert.equal(await wait("Boolean(document.querySelector('#catalog-prompt') && window.projectFocusFixture)"), true);
    await evaluate("localStorage.setItem('settingsFixtureOwned', 'true')");
    await command("Page.reload");
    assert.equal(await wait("Boolean(document.querySelector('#session-prompt') && document.querySelector('#project-list') && window.projectFocusFixture)"), true);

    // 1. External deep link switches from an existing session to a NEW session composer, prefills without sending, and shows warning banner.
    await evaluate(`window.projectFocusFixture.notify({
      kind: "open-new-session", runningSessions: 0, busyTerminals: 0, projectId: "project", spaceId: null,
      newSession: { projectId: "project", spaceId: null, prompt: "/reconcile-budget", externalLink: true, promptTruncated: false, originalPromptLength: 0 }
    })`);
    assert.equal(await wait("Boolean(document.querySelector('.external-link-prompt-notice')) && (document.querySelector('#catalog-prompt .view-lines')?.textContent ?? '').includes('/reconcile-budget')"), true);
    const bannerText = await evaluate("document.querySelector('.external-link-prompt-notice')?.textContent ?? ''");
    assert.match(bannerText, /Prompt from an external link/);
    assert.equal(await evaluate("settingsShellFixture.creates.length"), 0, "External link must never auto-create a session.");
    assert.equal(await evaluate("settingsShellFixture.sends.length"), 0, "External link must never auto-send a prompt.");

    // A rapid second request must not overwrite the visible draft. Reloading retains its warning.
    await evaluate(`window.projectFocusFixture.notify({
      kind: "open-new-session", runningSessions: 0, busyTerminals: 0,
      newSession: { projectId: "project", spaceId: null, prompt: "replacement", externalLink: true }
    })`);
    assert.equal(await wait("document.body.innerText.includes('Kept your existing draft')"), true);
    assert.equal(await evaluate("localStorage.getItem('codealta.desktop.localPrompt.\\\"project\\\"')"), "/reconcile-budget");
    await evaluate(`localStorage.setItem("testColdStart", JSON.stringify({
      kind: "open-new-session", runningSessions: 0, busyTerminals: 0,
      newSession: { projectId: "project", spaceId: null, prompt: null, externalLink: true }
    }))`);
    await command("Page.reload");
    assert.equal(await wait("Boolean(document.querySelector('.external-link-prompt-notice')) && document.querySelector('#catalog-prompt .view-lines')?.textContent.includes('/reconcile-budget')"), true);

    // Clear removes both the prompt text and the banner.
    await evaluate(`Array.from(document.querySelectorAll('.external-link-prompt-notice button')).find(b => b.textContent?.trim() === 'Clear')?.click()`);
    assert.equal(await wait("!document.querySelector('.external-link-prompt-notice') && !(document.querySelector('#catalog-prompt .view-lines')?.textContent ?? '').includes('/reconcile-budget')"), true);

    // 2. A warm start leaves Settings. Dismiss hides the count while keeping the prompt text.
    await evaluate("document.querySelector('button.activity-settings').click()");
    assert.equal(await wait("!!document.querySelector('.settings-dialog-navigation')"), true);
    const longPrompt = "A".repeat(250);
    await evaluate(`window.projectFocusFixture.notify({
      kind: "open-new-session", runningSessions: 0, busyTerminals: 0, projectId: "project", spaceId: null,
      newSession: { projectId: "project", spaceId: null, prompt: ${JSON.stringify(longPrompt)}, externalLink: true, promptTruncated: true, originalPromptLength: 5400 }
    })`);
    assert.equal(await wait("!document.querySelector('.settings-dialog-navigation') && (document.querySelector('.external-link-prompt-notice')?.textContent ?? '').includes('5400')"), true);
    await evaluate(`document.querySelector('.external-link-prompt-notice button[aria-label="Dismiss"]')?.click()`);
    assert.equal(await wait("!document.querySelector('.external-link-prompt-notice') && (document.querySelector('#catalog-prompt .view-lines')?.textContent ?? '').includes('AAAAAAAAAA')"), true);

    assert.equal(await evaluate("localStorage.getItem('codealta.desktop.externalPrompt.\\\"project\\\"')"), null);

    // 3. Unknown folder confirmation dialog: Cancel then Approve.
    await evaluate(`window.projectFocusFixture.notify({
      kind: "deep-link-confirm-folder", runningSessions: 0, busyTerminals: 0,
      deepLinkConfirm: { requestId: "req-cancel", folder: "C:\\\\Code\\\\untrusted-repo", spaceName: "Work", prompt: "Inspect README", promptTruncated: false, originalPromptLength: 0 }
    })`);
    assert.equal(await wait("Boolean(document.querySelector('.deep-link-folder-dialog')) && (document.querySelector('.deep-link-folder-path')?.textContent ?? '') === 'C:\\\\Code\\\\untrusted-repo'"), true);
    const dialogPreview = await evaluate("document.querySelector('.deep-link-folder-prompt')?.textContent ?? ''");
    assert.equal(dialogPreview, "Inspect README");
    await evaluate(`window.projectFocusFixture.notify({
      kind: "deep-link-confirm-folder", runningSessions: 0, busyTerminals: 0,
      deepLinkConfirm: { requestId: "req-cancel", folder: "different", spaceName: null, prompt: null }
    })`);
    await evaluate(`Array.from(document.querySelectorAll('.deep-link-folder-dialog button')).find(b => b.textContent?.trim() === 'Cancel')?.click()`);
    assert.equal(await wait("!document.querySelector('.deep-link-folder-dialog') && window.projectFocusFixture.deepLinkResolutions.length === 1"), true);

    await evaluate(`window.projectFocusFixture.notify({
      kind: "deep-link-confirm-folder", runningSessions: 0, busyTerminals: 0,
      deepLinkConfirm: { requestId: "req-approve", folder: "C:\\\\Code\\\\approved-repo", spaceName: null, prompt: "/review", promptTruncated: false, originalPromptLength: 0 }
    })`);
    assert.equal(await wait("Boolean(document.querySelector('.deep-link-folder-dialog')) && (document.querySelector('.deep-link-folder-path')?.textContent ?? '') === 'C:\\\\Code\\\\approved-repo'"), true);
    await evaluate(`Array.from(document.querySelectorAll('.deep-link-folder-dialog button')).find(b => b.textContent?.trim() === 'Add project and open')?.click()`);
    assert.equal(await wait("!document.querySelector('.deep-link-folder-dialog') && window.projectFocusFixture.deepLinkResolutions.length === 2"), true);

    const resolutions = await evaluate("window.projectFocusFixture.deepLinkResolutions");
    assert.deepEqual(resolutions, [
      { requestId: "req-cancel", approve: false },
      { requestId: "req-approve", approve: true },
    ]);
    // A policy change retires even an already displayed confirmation, without approving it.
    await evaluate(`window.projectFocusFixture.notify({ kind: "deep-link-confirm-folder",
      deepLinkConfirm: { requestId: "req-stale", folder: "stale", spaceName: null, prompt: null } })`);
    assert.equal(await wait("document.querySelector('.deep-link-folder-path')?.textContent === 'stale'"), true);
    await evaluate(`localStorage.setItem("testBlockLinks", "true"); window.projectFocusFixture.notify({ kind: "deep-links-policy" })`);
    assert.equal(await wait("!document.querySelector('.deep-link-folder-dialog')"), true);
    assert.equal(await evaluate("window.projectFocusFixture.deepLinkResolutions.length"), 2);
    assert.equal(await evaluate("settingsShellFixture.sends.length + settingsShellFixture.creates.length"), 0);
    await evaluate("document.querySelector('button.activity-settings').click()");
    assert.equal(await wait("!!document.querySelector('.settings-dialog-navigation button[data-settings-section=general]')"), true);
    await evaluate("document.querySelector('.settings-dialog-navigation button[data-settings-section=general]').click()");
    assert.equal(await wait("document.querySelector('#settings-deep-links')?.disabled && !document.querySelector('#settings-deep-links').checked"), true);
    await evaluate("localStorage.removeItem('testBlockLinks'); projectFocusFixture.notify({kind:'deep-links-policy'})");
    assert.equal(await wait("document.querySelector('#settings-deep-links')?.checked && !document.querySelector('#settings-deep-links').disabled"), true);
    await evaluate("document.querySelector('#settings-deep-links').click()");
    assert.equal(await wait("projectFocusFixture.shell.includes('setDeepLinks:false') && !document.querySelector('#settings-deep-links').checked"), true);

    // An external request must wait for the real editor guard before changing either space's draft.
    await evaluate("localStorage.clear(); localStorage.setItem('settingsFixtureOwned','true'); localStorage.setItem('settingsFixtureSecondProject','true'); localStorage.setItem('codealta.desktop.space.v1','work')");
    await command("Page.reload");
    assert.equal(await wait("document.querySelector('.space-switch-name')?.textContent === 'Work' && !!document.querySelector('#project-list')"), true);
    await evaluate("document.querySelector('#project-list button[title=\"Open the code editor\"]').click()");
    assert.equal(await wait("!!document.querySelector('.project-editor .editor-new-file')"), true);
    await evaluate("document.querySelector('.project-editor .editor-new-file').click()");
    const editor = ".project-editor .monaco-editor :is(.inputarea, .native-edit-context)";
    assert.equal(await wait("!!document.querySelector('" + editor + "')"), true);
    await evaluate("document.querySelector('" + editor + "').focus()");
    await command("Input.insertText", { text: "unsaved" });
    assert.equal(await wait("!!document.querySelector('.project-editor .editor-tab-close[title=\"Unsaved changes\"]')"), true);
    const switchRequest = "projectFocusFixture.notify({kind:'open-new-session', newSession:{projectId:'project',spaceId:'default',prompt:'inspect',externalLink:true}})";
    await evaluate(switchRequest);
    assert.equal(await wait("!!document.querySelector('.unsaved-file-dialog')"), true);
    assert.equal(await evaluate("localStorage.getItem('codealta.desktop.localPrompt.\\\"project\\\"')"), null);
    await evaluate("[...document.querySelectorAll('.unsaved-file-dialog button')].find(button=>button.textContent==='Cancel').click()");
    assert.equal(await wait("!document.querySelector('.unsaved-file-dialog') && document.querySelector('.space-switch-name')?.textContent === 'Work'"), true);
    assert.equal(await evaluate("document.querySelector('.project-editor .view-lines').textContent"), "unsaved");
    assert.equal(await evaluate("localStorage.getItem('codealta.desktop.externalPrompt.\\\"project\\\"')"), null);
    await evaluate(switchRequest);
    assert.equal(await wait("!!document.querySelector('.unsaved-file-dialog')"), true);
    await evaluate("[...document.querySelectorAll('.unsaved-file-dialog button')].find(button=>button.textContent==='Discard').click()");
    assert.equal(await wait("document.querySelector('.space-switch-name')?.textContent === 'Default' && !!document.querySelector('.external-link-prompt-notice') && document.querySelector('#catalog-prompt .view-lines')?.textContent.includes('inspect')"), true);
    assert.equal(await evaluate("settingsShellFixture.sends.length + settingsShellFixture.creates.length"), 0);
    assert.deepEqual(exceptions, [], `Unexpected console/runtime errors: ${exceptions.join("\n")}`);
  } finally {
    if (socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify({ id: 9999, method: "Browser.close" }));
    try { socket?.close(); } catch { }
    await endBrowser(browser);
    await rm(root, { recursive: true, force: true, maxRetries: 8, retryDelay: 100 });
  }
});
