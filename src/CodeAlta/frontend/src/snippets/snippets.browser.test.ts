import assert from "node:assert/strict";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { build, type Plugin } from "esbuild";
import { edge, withCanvas } from "../statistics/browserHarness";
import { testLimit } from "../testTime";

const editorWorker: Plugin = {
  name: "editor-worker",
  setup(bundle) {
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
};

const options = {
  entry: "../snippets/snippets.mount.tsx",
  fixture: "snippetsFixture",
  rpcFixture: "../demo-api.ts",
  styles: ["../settings/settings.css", "../snippets/snippets.css"],
  width: 1280,
  height: 860,
  plugins: [editorWorker],
} as const;

const setInput = (selector: string, value: string, element: "HTMLInputElement" | "HTMLTextAreaElement" | "HTMLSelectElement" = "HTMLInputElement") => `(() => {
  const el = document.querySelector(${JSON.stringify(selector)});
  Object.getOwnPropertyDescriptor(${element}.prototype, 'value').set.call(el, ${JSON.stringify(value)});
  el.dispatchEvent(new Event(${element === "HTMLSelectElement" ? "'change'" : "'input'"}, { bubbles: true }));
  return true;
})()`;

test("PromptEditor recalls effective snippet on Ctrl+1, quick-creates on Ctrl+Shift+3 with visual highlight & QuickCreateBar, and popup inserts & opens Settings", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`window.snippetsFixture && document.querySelector('#session-prompt .monaco-editor')`, "prompt editor mounted");

    // 1. Place caret at end and press Ctrl+1 -> inserts Project snippet ("Run dotnet test -c Debug.") which overrides Global Ctrl+1.
    await page.evaluate(`snippetsFixture.selectRange(22, 22); true`);
    await page.evaluate(`document.querySelector('#session-prompt').dispatchEvent(new KeyboardEvent('keydown', { key: '1', code: 'Digit1', ctrlKey: true, bubbles: true, cancelable: true })); true`);
    await page.until(`snippetsFixture.getText().includes('Run dotnet test -c Debug.')`, "project Ctrl+1 snippet inserted");
    assert.ok(!(await page.evaluate<string>(`snippetsFixture.getText()`)).includes("Generic review."), "project overrides global");

    // 2. Select "before selection" and press Ctrl+Shift+3 -> saves snippet, marks selection with .snippet-marked, and shows QuickCreateBar.
    await page.evaluate(`snippetsFixture.selectRange(6, 22); true`);
    await page.evaluate(`document.querySelector('#session-prompt').dispatchEvent(new KeyboardEvent('keydown', { key: '3', code: 'Digit3', ctrlKey: true, shiftKey: true, bubbles: true, cancelable: true })); true`);
    await page.until(`document.querySelector('.snippet-quick-bar') && document.querySelector('.snippet-marked')`, "quick-create bar and Monaco mark shown");
    assert.equal(await page.evaluate(`snippetsFixture.held.items.some(i => i.shortcut === 3 && i.scope === 'project')`), true);

    // Move the quick-created snippet live from Project -> Global via SegmentedControl.
    await page.evaluate(`[...document.querySelectorAll('.snippet-quick-bar-scope button')].find(b => b.textContent.trim() === 'Global')?.click(); true`);
    await page.until(`snippetsFixture.held.items.some(i => i.shortcut === 3 && i.scope === 'global')`, "quick-created snippet moved to global");

    // Undo removes the quick-created snippet and dismisses the bar.
    await page.evaluate(`[...document.querySelectorAll('.snippet-quick-bar button')].find(b => b.textContent.trim() === 'Undo')?.click(); true`);
    await page.until(`!document.querySelector('.snippet-quick-bar') && !snippetsFixture.held.items.some(i => i.shortcut === 3)`, "undo deleted quick-created snippet");

    // A rename and a single click on a scope must not race a blur save. Each scope regains its own shortcut.
    await page.evaluate(`snippetsFixture.selectRange(6, 22); document.querySelector('#session-prompt').dispatchEvent(new KeyboardEvent('keydown', { key: '&', code: 'Digit1', ctrlKey: true, shiftKey: true, bubbles: true, cancelable: true })); true`);
    await page.until(`document.querySelector('.snippet-quick-bar .snippet-displaced-tag')`, "shortcut displaced");
    await page.evaluate(`document.querySelector('.snippet-quick-bar-title input').focus(); true`);
    await page.evaluate(setInput(".snippet-quick-bar-title input", "Renamed"));
    await page.evaluate(`(() => { const button = [...document.querySelectorAll('.snippet-quick-bar-scope button')].find(b => b.textContent.trim() === 'Global'); button.focus(); button.click(); return true; })()`);
    await page.until(`snippetsFixture.held.items.some(i => i.scope === 'global' && i.title === 'Renamed' && i.shortcut === 1)`, "edited snippet moved");
    assert.equal(await page.evaluate(`snippetsFixture.held.items.find(i => i.id === 'proj-review').shortcut`), 1);
    await page.evaluate(`[...document.querySelectorAll('.snippet-quick-bar button')].find(b => b.textContent.trim() === 'Undo').click(); true`);
    await page.until(`!document.querySelector('.snippet-quick-bar') && snippetsFixture.held.items.find(i => i.id === 'global-review').shortcut === 1`, "global slot restored");
    assert.equal(await page.evaluate(`snippetsFixture.held.items.length`), 4);

    // 3. Open SnippetsDialog via Ctrl+Shift+S, verify overridden badge on Global Ctrl+1, search, insert, and click Manage in Settings.
    await page.evaluate(`document.querySelector('#session-prompt').dispatchEvent(new KeyboardEvent('keydown', { key: 'S', code: 'KeyS', ctrlKey: true, shiftKey: true, bubbles: true, cancelable: true })); true`);
    await page.until(`document.querySelector('.snippets-dialog .snippets-dialog-list')`, "snippets popup opened");
    assert.equal(await page.evaluate(`!!document.querySelector('.snippets-dialog .snippet-key-overridden')`), true, "overridden global Ctrl+1 is marked");

    await page.evaluate(`document.querySelector('.snippets-dialog-search-bar input').dispatchEvent(new KeyboardEvent('keydown', { key: '1', code: 'Numpad1', repeat: true, ctrlKey: true, bubbles: true, cancelable: true })); true`);
    assert.equal(await page.evaluate(`!!document.querySelector('.snippets-dialog')`), true, "held slot key does not auto-insert");
    await page.evaluate(setInput(".snippets-dialog-search-bar input", "Plain"));
    await page.until(`document.querySelectorAll('.snippets-dialog-row').length === 1`, "filtered to Plain template");
    await page.click(".snippets-dialog-row");
    await page.until(`!document.querySelector('.snippets-dialog') && snippetsFixture.getText().includes('Explain step by step.')`, "popup inserted snippet and closed");

    // The disabled quick-create guard also applies inside a read-only composer's expanded editor.
    assert.equal(await page.evaluate(`snippetsFixture.watcherCount()`), 1, "StrictMode did not leave a second watch");
    await page.evaluate(`snippetsFixture.setExpanded(true); true`);
    await page.until(`document.querySelector('.expanded-prompt-dialog[open] .monaco-editor')`, "expanded prompt mounted");
    const expandedKey = (init: object) => `document.querySelector('.expanded-prompt-dialog .prompt-editor').dispatchEvent(new KeyboardEvent('keydown', { bubbles: true, cancelable: true, ...${JSON.stringify(init)} }))`;
    assert.equal(await page.evaluate(expandedKey({ key: "2", code: "Digit2", ctrlKey: true, shiftKey: true })), true, "quick-create not intercepted");
    await page.evaluate(expandedKey({ key: "S", code: "KeyS", ctrlKey: true, shiftKey: true }));
    await page.until(`document.querySelector('.snippets-dialog-search-bar input') === document.activeElement`, "nested popup focused");
    await page.evaluate(`document.activeElement.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true })); true`);
    await page.until(`!document.querySelector('.snippets-dialog') && document.querySelector('.expanded-prompt-dialog[open]')`, "Escape only closed the popup");
    assert.equal(await page.evaluate(expandedKey({ key: "2", code: "Numpad2", ctrlKey: true })), false, "recall intercepted");
    await page.until(`snippetsFixture.getText().includes('Include release checklist.')`, "expanded prompt accepts recall");
    await page.evaluate(expandedKey({ key: "Escape" }));
    await page.until(`!document.querySelector('.expanded-prompt-dialog') && snippetsFixture.getText().includes('Include release checklist.')`, "recall retained after closing expanded prompt");

    // A project switch invalidates quick-create actions even if the same prompt remains mounted.
    await page.evaluate(`snippetsFixture.selectRange(0, 5); document.querySelector('#session-prompt').dispatchEvent(new KeyboardEvent('keydown', { key: '7', code: 'Numpad7', ctrlKey: true, altKey: true, bubbles: true, cancelable: true })); true`);
    await page.until(`document.querySelector('.snippet-quick-bar')`, "alternate quick-create shortcut");
    await page.evaluate(`snippetsFixture.setProjectId('second'); true`);
    await page.until(`!document.querySelector('.snippet-quick-bar') && !document.querySelector('.snippet-marked')`, "project switch clears quick actions");

    // Reopen popup and jump straight to Settings -> Snippets.
    await page.evaluate(`snippetsFixture.openPopup(); true`);
    await page.until(`document.querySelector('.snippets-dialog-footer')`, "popup reopened");
    await page.evaluate(`[...document.querySelectorAll('.snippets-dialog-footer button')].find(b => b.textContent.includes('Manage in Settings'))?.click(); true`);
    await page.until(`document.querySelector('.snippet-settings') && document.querySelector('.snippet-settings-editor .monaco-editor')`, "Settings -> Snippets mounted with Monaco CodeEditor");

    // 4. In Settings -> Snippets: verify scope filter, save with revision conflict notice, and successful save.
    assert.equal(await page.evaluate(`snippetsFixture.held.openedSettings`), 1);
    assert.equal(await page.evaluate(`snippetsFixture.watcherCount()`), 2, "one watcher each for prompt and Settings");
    await page.evaluate(`snippetsFixture.held.forceConflict = true; true`);
    await page.evaluate(setInput("#snippet-title", "Project review v2"));
    await page.until(`[...document.querySelectorAll('.settings-editor-footer button')].find(b => b.textContent.trim() === 'Save')?.disabled === false`, "Save enabled");
    await page.evaluate(`[...document.querySelectorAll('.settings-editor-footer button')].find(b => b.textContent.trim() === 'Save')?.click(); true`);
    await page.until(`document.querySelector('.snippet-settings [role=alert].bp6-callout')?.textContent.includes('changed on disk')`, "conflict warning shown");

    // Retry save succeeds.
    await page.evaluate(`[...document.querySelectorAll('.settings-editor-footer button')].find(b => b.textContent.trim() === 'Save')?.click(); true`);
    await page.until(`document.querySelector('.snippet-settings [role=status].bp6-callout')?.textContent.includes('Saved.')`, "save succeeded");
    assert.equal(await page.evaluate(`snippetsFixture.held.items.find(i => i.id === 'proj-review')?.title`), "Project review v2");

    await page.until(`document.querySelector('#snippet-title')?.value === 'Project review v2'`, "saved title loaded");
    await page.evaluate(setInput("#snippet-title", "My unsaved draft"));
    assert.equal(await page.evaluate(`document.querySelector('#settings-snippets-project').disabled`), true, "cannot silently discard a dirty draft by changing project");
    await page.evaluate(`snippetsFixture.held.items[0].revision++; snippetsFixture.held.items[0].title = "External"; snippetsFixture.notify(); true`);
    await page.until(`document.querySelector('.snippet-settings-form [role=alert]')?.textContent.includes('changed on disk')`, "live conflict detected");
    assert.equal(await page.evaluate(`document.querySelector('#snippet-title').value`), "My unsaved draft");
    await page.evaluate(`[...document.querySelectorAll('.settings-editor-footer button')].find(b => b.textContent.trim() === 'Revert').click(); true`);
    await page.until(`document.querySelector('#snippet-title').value === 'External'`, "revert uses latest baseline");
    const initialRevision = await page.evaluate<number>(`snippetsFixture.held.items[0].revision`);
    await page.evaluate(setInput("#snippet-title", "Moved and edited"));
    await page.evaluate(`[...document.querySelectorAll('.snippet-settings-fields button')].find(b => b.textContent.trim() === 'Space').click(); true`);
    await page.evaluate(`[...document.querySelectorAll('.settings-editor-footer button')].find(b => b.textContent.trim() === 'Save').click(); true`);
    await page.until(`snippetsFixture.held.items.some(i => i.scope === 'space' && i.title === 'Moved and edited' && i.revision === ${initialRevision + 1})`, "move and edit made one change");
  }, options);
});
