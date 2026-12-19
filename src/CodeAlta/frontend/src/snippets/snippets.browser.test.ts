import assert from "node:assert/strict";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { build, type Plugin } from "esbuild";
import { edge, withCanvas, type Page } from "../statistics/browserHarness";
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

async function openDraft(page: Page, slot: number, expanded = false) {
  const selector = expanded ? ".expanded-prompt-dialog .prompt-editor" : "#session-prompt";
  await page.until(`document.querySelector('${selector} .monaco-editor')`, "prompt mounted");
  await page.evaluate(`snippetsFixture.${expanded ? "selectExpandedRange" : "selectRange"}(0, 5);
    document.querySelector('${selector}').dispatchEvent(new KeyboardEvent('keydown', {
      key: '${slot}', code: 'Digit${slot}', ctrlKey: true, shiftKey: true, bubbles: true, cancelable: true })); true`);
  await page.until(`document.activeElement.matches('.snippet-quick-bar-title input')`, "draft focused");
}

test("Quick-create handles the full Enter keystroke without a second Blueprint click", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  await withCanvas(async page => {
    await openDraft(page, 4);
    await page.key("Tab", 9);
    await page.key("ArrowRight", 39);
    await page.key(" ", 32);
    assert.equal(await page.evaluate(`document.activeElement.matches('.snippet-quick-bar-scope button[aria-checked=true]') && document.activeElement.textContent.trim()`), "Space");
    await page.key("Tab", 9);
    assert.equal(await page.evaluate(`document.activeElement.matches('.snippet-quick-bar-actions button:first-child')`), true);
    for (const init of [{ ctrlKey: true }, { shiftKey: true }, { altKey: true }, { metaKey: true }, { repeat: true }, { isComposing: true }, { keyCode: 229 }]) {
      await page.evaluate(`for (const type of ['keydown', 'keyup']) document.activeElement.dispatchEvent(new KeyboardEvent(type,
        { key: 'Enter', bubbles: true, cancelable: true, ...(type === 'keydown' ? ${JSON.stringify(init)} : {}) })); true`);
      assert.equal(await page.evaluate(`snippetsFixture.held.saveCalls.length`), 0, JSON.stringify(init));
    }
    await page.evaluate(`snippetsFixture.held.failNextSave = "Try again"; true`);
    await page.key("Enter", 13);
    assert.equal(await page.evaluate(`snippetsFixture.held.saveCalls.length`), 1, "key-up cannot retry a failed save");
    assert.equal(await page.evaluate(`document.activeElement.matches('.snippet-quick-bar-title input')`), true, "ready to retry");
    await page.evaluate(`document.querySelector('.snippet-quick-bar-actions button:last-child').focus(); true`);
    await page.key("Enter", 13);
    assert.equal(await page.evaluate(`!!document.querySelector('.snippet-quick-bar')`), false);
    assert.equal(await page.evaluate(`snippetsFixture.held.saveCalls.length`), 1, "Enter on Cancel does not save");
  }, options);
});

test("Quick-create requires confirmation when a free slot became occupied and shows both conflicts on retry", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  await withCanvas(async page => {
    await openDraft(page, 4);
    await page.evaluate(setInput(".snippet-quick-bar-title input", "Keep my title"));
    await page.clickText(".snippet-quick-bar-scope button", "Global");
    const altKey = (key: string) => `document.activeElement.dispatchEvent(new KeyboardEvent('keydown',
      { key: '${key}', code: 'Digit1', ctrlKey: true, altKey: true, bubbles: true, cancelable: true }))`;
    assert.equal(await page.evaluate(altKey("{")), true, "AltGr symbol left alone");
    assert.equal(await page.evaluate(altKey("1")), false, "Ctrl+Alt+1 updates slot");
    await page.until(`document.querySelector('.snippet-displaced-tag')?.textContent.includes('Global review')`, "new slot warning");
    await page.evaluate(`document.activeElement.dispatchEvent(new KeyboardEvent('keydown',
      { key: '4', code: 'Digit4', ctrlKey: true, shiftKey: true, bubbles: true, cancelable: true })); true`);
    await page.until(`!document.querySelector('.snippet-displaced-tag')`, "free slot");
    // Another writer bound the slot before the watch notification reached us.
    await page.evaluate(`snippetsFixture.held.items[3].shortcut = 4; snippetsFixture.held.items[0].shortcut = 4; true`);
    await page.key("Enter", 13);
    assert.equal(await page.evaluate(`snippetsFixture.held.items[3].shortcut`), 4, "unseen holder kept its slot");
    await page.until(`document.querySelector('.snippet-displaced-tag')?.textContent.includes('Plain template') &&
      document.querySelector('.snippet-override-tag')?.textContent.includes('Project')`, "refreshed both warnings");
    await page.key("Enter", 13);
    await page.until(`!document.querySelector('.snippet-quick-bar')`, "explicit retry saved");
    assert.equal(await page.evaluate(`snippetsFixture.held.items.some(i => i.scope === 'global' && i.shortcut === 4 && i.title === 'Keep my title')`), true);
  }, options);
});

test("Quick-create keeps a pending save in the expanded editor and respects moved focus", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  await withCanvas(async page => {
    await page.evaluate(`snippetsFixture.setExpanded(true, true); snippetsFixture.held.deferNextSave = true; true`);
    await openDraft(page, 3, true);
    await page.key("Enter", 13);
    assert.equal(await page.evaluate(`!!document.activeElement.closest('.snippet-quick-bar')`), true, "busy bar keeps keyboard focus");
    await page.key("Escape", 27);
    await page.evaluate(`snippetsFixture.selectExpandedRange(0, 5); true`);
    await page.key("Escape", 27);
    await page.evaluate(`document.activeElement.dispatchEvent(new KeyboardEvent('keydown',
      { key: '2', code: 'Digit2', ctrlKey: true, altKey: true, bubbles: true, cancelable: true })); true`);
    assert.equal(await page.evaluate(`document.querySelector('.snippet-key-tag')?.textContent`), "Ctrl+3", "busy draft cannot be dismissed or replaced");
    await page.evaluate(`document.querySelector('.expanded-prompt-dialog .app-window-close').focus(); snippetsFixture.resolveDeferredSave(); true`);
    await page.until(`!document.querySelector('.snippet-quick-bar')`, "pending save finished");
    assert.equal(await page.evaluate(`document.activeElement.matches('.expanded-prompt-dialog .app-window-close')`), true, "completion did not steal focus");
    assert.equal(await page.evaluate(`snippetsFixture.held.saveCalls.length`), 1);
  }, options);
});

test("Quick-create expires on prompt or context changes, even during a save", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  await withCanvas(async page => {
    for (const change of ["setText('Updated draft')", "setEpoch('epoch-2')", "setSpaceId(null)", "setProjectId(null)", "setCovered(true)"]) {
      await openDraft(page, 5);
      await page.evaluate(`snippetsFixture.${change}; true`);
      await page.until(`!document.querySelector('.snippet-quick-bar') && !document.querySelector('.snippet-marked')`, change);
    }
    const shortcut = `document.querySelector('#session-prompt').dispatchEvent(new KeyboardEvent('keydown',
      { key: '5', code: 'Digit5', ctrlKey: true, shiftKey: true, bubbles: true, cancelable: true }))`;
    assert.equal(await page.evaluate(shortcut), true, "covered prompt ignores quick-create");
    await page.evaluate(`snippetsFixture.setCovered(false); snippetsFixture.held.deferNextSave = true; true`);
    await page.until(`!document.querySelector('#session-prompt.covered')`, "prompt visible");
    await openDraft(page, 5);
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.snippet-quick-bar-scope button:not(:disabled)')].map(b => b.textContent.trim())`), ["Global"]);
    await page.key("Enter", 13);
    await page.evaluate(`snippetsFixture.setText(""); true`);
    await page.until(`!document.querySelector('.snippet-quick-bar')`, "cleared prompt invalidated pending save");
    await page.evaluate(`snippetsFixture.setText("Another draft"); true`);
    await page.until(`snippetsFixture.getText() === "Another draft"`, "new prompt");
    await openDraft(page, 6);
    await page.evaluate(`snippetsFixture.resolveDeferredSave(); true`);
    await page.until(`snippetsFixture.held.items.some(i => i.shortcut === 5)`, "old save completed");
    assert.equal(await page.evaluate(`document.activeElement.matches('.snippet-quick-bar-title input') && document.activeElement.value`), "Anoth");
    assert.equal(await page.evaluate(`snippetsFixture.held.saveCalls.length`), 1);
    assert.equal(await page.evaluate(`!!document.querySelector('.app-toaster-layer')`), false, "no stale toast");
  }, options);
});

test("Quick-create keeps the expanded editor usable at minimum size", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  await withCanvas(async page => {
    await openDraft(page, 1);
    const background = "getComputedStyle(document.querySelector('.snippet-quick-bar')).backgroundColor";
    const dark = await page.evaluate(background);
    assert.equal(await page.evaluate(`(() => { const bar = document.querySelector('.snippet-quick-bar'); return bar.scrollWidth <= bar.clientWidth; })()`), true, "regular composer wraps");
    await page.evaluate(`document.documentElement.classList.remove("bp6-dark"); document.documentElement.dataset.theme = "light"; snippetsFixture.setExpanded(true, true); true`);
    await page.until(`!document.querySelector('.snippet-quick-bar')`, "disabled regular prompt dropped its draft");
    await openDraft(page, 1, true);
    const light = await page.evaluate(background);
    assert.notEqual(light, "rgba(0, 0, 0, 0)", "opaque light surface");
    assert.notEqual(light, dark, "bar follows the theme");
    await page.evaluate(`snippetsFixture.held.failNextSave = "x".repeat(150); true`);
    await page.key("Enter", 13);
    await page.until(`document.querySelector('.snippet-quick-bar-error')`, "long error visible");
    assert.equal(await page.evaluate(`document.querySelector('.expanded-prompt-panes .prompt-editor').clientHeight >= 56`), true, "editor has room for text");
    assert.equal(await page.evaluate(`(() => { const body = document.querySelector('.app-window-body'); return body.scrollWidth <= body.clientWidth; })()`), true, "no horizontal overflow");
    await page.evaluate(`document.querySelector('.expanded-prompt-dialog .app-window-close').focus(); true`);
    await page.key("Escape", 27);
    assert.equal(await page.evaluate(`!!document.querySelector('.expanded-prompt-dialog[open]') && !document.querySelector('.snippet-quick-bar')`), true, "dialog Escape discards only the draft");
  }, { ...options, width: 460, height: 320 });
});

test("PromptEditor recalls effective snippet on Ctrl+1, confirms or cancels quick-create on Ctrl+Shift+1..9 before saving, and popup inserts & opens Settings", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`window.snippetsFixture && document.querySelector('#session-prompt .monaco-editor')`, "prompt editor mounted");

    // 1. Place caret at end and press Ctrl+1 -> inserts Project snippet ("Run dotnet test -c Debug.") which overrides Global Ctrl+1.
    await page.evaluate(`snippetsFixture.selectRange(22, 22); true`);
    await page.evaluate(`document.querySelector('#session-prompt').dispatchEvent(new KeyboardEvent('keydown', { key: '1', code: 'Digit1', ctrlKey: true, bubbles: true, cancelable: true })); true`);
    await page.until(`snippetsFixture.getText().includes('Run dotnet test -c Debug.')`, "project Ctrl+1 snippet inserted");
    assert.ok(!(await page.evaluate<string>(`snippetsFixture.getText()`)).includes("Generic review."), "project overrides global");

    // 2. Select "before selection" and press Ctrl+Shift+1 -> opens pending QuickCreateBar WITHOUT saving yet.
    await page.evaluate(`snippetsFixture.selectRange(6, 22); true`);
    await page.evaluate(`document.querySelector('#session-prompt').dispatchEvent(new KeyboardEvent('keydown', { key: '&', code: 'Digit1', ctrlKey: true, shiftKey: true, bubbles: true, cancelable: true })); true`);
    await page.until(`document.querySelector('.snippet-quick-bar') && document.querySelector('.snippet-marked')`, "quick-create confirmation bar and Monaco mark shown");
    assert.equal(await page.evaluate<number>(`snippetsFixture.held.saveCalls.length`), 0, "Ctrl+Shift+1 must not save before confirmation");
    assert.equal(await page.evaluate(`document.activeElement === document.querySelector('.snippet-quick-bar-title input')`), true, "title input is focused");
    assert.equal(await page.evaluate(`(() => { const i = document.querySelector('.snippet-quick-bar-title input'); return i.selectionStart === 0 && i.selectionEnd === i.value.length; })()`), true, "title text is selected");
    assert.ok((await page.evaluate<string>(`document.querySelector('.snippet-quick-bar .snippet-displaced-tag')?.textContent ?? ''`)).includes("Project review"), "project displacement warning shown");

    // Switching scope in the bar updates the displacement/override warning live with 0 RPC calls.
    await page.evaluate(`[...document.querySelectorAll('.snippet-quick-bar-scope button')].find(b => b.textContent.trim() === 'Space')?.click(); true`);
    await page.until(`!document.querySelector('.snippet-quick-bar .snippet-displaced-tag') && document.querySelector('.snippet-quick-bar .snippet-override-tag')?.textContent.includes('Project')`, "space scope shows project override instead of displacement");
    await page.evaluate(`[...document.querySelectorAll('.snippet-quick-bar-scope button')].find(b => b.textContent.trim() === 'Global')?.click(); true`);
    await page.until(`document.querySelector('.snippet-quick-bar .snippet-displaced-tag')?.textContent.includes('Global review')`, "global displacement warning updated live");
    assert.equal(await page.evaluate<number>(`snippetsFixture.held.saveCalls.length`), 0, "scope switching in pending bar makes 0 save calls");

    // Pressing Esc cancels cleanly, removes highlight, restores focus to Monaco, and makes 0 save calls.
    await page.evaluate(`document.activeElement.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true })); true`);
    await page.until(`!document.querySelector('.snippet-quick-bar') && !document.querySelector('.snippet-marked')`, "Escape dismissed pending bar and highlight");
    assert.equal(await page.evaluate<number>(`snippetsFixture.held.saveCalls.length`), 0, "Escape wrote nothing to disk");
    assert.equal(await page.evaluate(`document.querySelector('#session-prompt')?.contains(document.activeElement)`), true, "focus returned to prompt editor after Escape");

    // Reopen on Ctrl+Shift+3, replace from Monaco with Ctrl+Shift+5, switch slot inside bar to Ctrl+Shift+4, then click Cancel -> still 0 save calls.
    await page.evaluate(`snippetsFixture.selectRange(6, 22); document.querySelector('#session-prompt').dispatchEvent(new KeyboardEvent('keydown', { key: '3', code: 'Digit3', ctrlKey: true, shiftKey: true, bubbles: true, cancelable: true })); true`);
    await page.until(`document.querySelector('.snippet-quick-bar .snippet-key-tag')?.textContent.trim() === 'Ctrl+3'`, "bar opened on Ctrl+3");
    await page.evaluate(`snippetsFixture.selectRange(0, 5); document.querySelector('#session-prompt').dispatchEvent(new KeyboardEvent('keydown', { key: '5', code: 'Digit5', ctrlKey: true, shiftKey: true, bubbles: true, cancelable: true })); true`);
    await page.until(`document.querySelector('.snippet-quick-bar .snippet-key-tag')?.textContent.trim() === 'Ctrl+5' && document.querySelector('.snippet-quick-bar-title input')?.value === 'Draft'`, "new Ctrl+Shift+5 replaced pending draft without saving");
    await page.evaluate(`document.querySelector('.snippet-quick-bar-title input').dispatchEvent(new KeyboardEvent('keydown', { key: '4', code: 'Digit4', ctrlKey: true, shiftKey: true, bubbles: true, cancelable: true })); true`);
    await page.until(`document.querySelector('.snippet-quick-bar .snippet-key-tag')?.textContent.trim() === 'Ctrl+4'`, "Ctrl+Shift+4 updated pending slot in place");
    await page.evaluate(`[...document.querySelectorAll('.snippet-quick-bar-actions button')].find(b => b.textContent.includes('Cancel'))?.click(); true`);
    await page.until(`!document.querySelector('.snippet-quick-bar') && !document.querySelector('.snippet-marked')`, "Cancel dismissed pending bar");
    assert.equal(await page.evaluate<number>(`snippetsFixture.held.saveCalls.length`), 0, "Cancel wrote nothing to disk");
    assert.equal(await page.evaluate(`document.querySelector('#session-prompt')?.contains(document.activeElement)`), true, "focus returned to prompt editor after Cancel");

    // Pressing Esc in Monaco while the bar is pending also cancels without saving.
    await page.evaluate(`snippetsFixture.selectRange(0, 5); document.querySelector('#session-prompt').dispatchEvent(new KeyboardEvent('keydown', { key: '8', code: 'Digit8', ctrlKey: true, shiftKey: true, bubbles: true, cancelable: true })); true`);
    await page.until(`document.querySelector('.snippet-quick-bar')`, "bar opened for Monaco Escape check");
    await page.evaluate(`document.querySelector('#session-prompt').dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true })); true`);
    await page.until(`!document.querySelector('.snippet-quick-bar') && !document.querySelector('.snippet-marked')`, "Monaco Escape cancelled pending bar");
    assert.equal(await page.evaluate<number>(`snippetsFixture.held.saveCalls.length`), 0, "Monaco Escape wrote nothing to disk");

    // Pressing Enter while focused on a Scope button validates and saves cleanly.
    await page.evaluate(`snippetsFixture.selectRange(0, 5); document.querySelector('#session-prompt').dispatchEvent(new KeyboardEvent('keydown', { key: '9', code: 'Digit9', ctrlKey: true, shiftKey: true, bubbles: true, cancelable: true })); true`);
    await page.until(`document.querySelector('.snippet-quick-bar .snippet-key-tag')?.textContent.trim() === 'Ctrl+9'`, "bar opened on Ctrl+9");
    await page.evaluate(`(() => { const b = [...document.querySelectorAll('.snippet-quick-bar-scope button')].find(x => x.textContent.trim() === 'Space'); b.focus(); b.click(); return true; })()`);
    await page.until(`document.querySelector('.snippet-quick-bar-scope button[aria-checked="true"]')?.textContent.trim() === 'Space'`, "Space scope selected");
    await page.evaluate(`document.activeElement.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })); true`);
    await page.until(`!document.querySelector('.snippet-quick-bar') && snippetsFixture.held.items.some(i => i.scope === 'space' && i.shortcut === 9)`, "Enter on scope button saved snippet");

    // RPC error keeps the bar open with user's edited title & scope preserved; retry with Enter succeeds and prevents double-submit while busy.
    const savesBeforeError = await page.evaluate<number>(`snippetsFixture.held.saveCalls.length`);
    await page.evaluate(`snippetsFixture.selectRange(6, 22); document.querySelector('#session-prompt').dispatchEvent(new KeyboardEvent('keydown', { key: '1', code: 'Digit1', ctrlKey: true, shiftKey: true, bubbles: true, cancelable: true })); true`);
    await page.until(`document.querySelector('.snippet-quick-bar .snippet-displaced-tag')`, "displacement warning shown for Ctrl+1");
    await page.evaluate(setInput(".snippet-quick-bar-title input", "Renamed global"));
    await page.evaluate(`[...document.querySelectorAll('.snippet-quick-bar-scope button')].find(b => b.textContent.trim() === 'Global')?.click(); true`);
    await page.until(`document.querySelector('.snippet-quick-bar .snippet-displaced-tag')?.textContent.includes('Global review')`, "global displacement shown");
    await page.evaluate(`snippetsFixture.held.failNextSave = 'Disk is read-only.'; true`);
    await page.evaluate(`document.querySelector('.snippet-quick-bar-title input').dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })); true`);
    await page.until(`document.querySelector('.snippet-quick-bar-error')?.textContent.includes('Disk is read-only.')`, "inline RPC error shown");
    assert.equal(await page.evaluate<string>(`document.querySelector('.snippet-quick-bar-title input').value`), "Renamed global", "edited title preserved after save error");
    assert.equal(await page.evaluate<string>(`document.querySelector('.snippet-quick-bar-scope button[aria-checked="true"]')?.textContent.trim()`), "Global", "selected scope preserved after save error");

    // Retry while deferred: a second Enter / Save click must not double-submit.
    await page.evaluate(`snippetsFixture.held.deferNextSave = true; true`);
    await page.evaluate(`[...document.querySelectorAll('.snippet-quick-bar-actions button')].find(b => b.textContent.includes('Save'))?.click(); true`);
    await page.until(`document.querySelector('.snippet-quick-bar-title input')?.disabled === true`, "controls disabled while saving");
    await page.evaluate(`document.querySelector('.snippet-quick-bar-actions button')?.click(); true`);
    await page.evaluate(`document.querySelector('.snippet-quick-bar')?.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })); true`);
    assert.equal(await page.evaluate<number>(`snippetsFixture.held.saveCalls.length`), savesBeforeError + 2, "double-submit prevented while saving");
    await page.evaluate(`snippetsFixture.resolveDeferredSave(); true`);
    await page.until(`!document.querySelector('.snippet-quick-bar') && !document.querySelector('.snippet-marked')`, "confirmed save closed bar and cleared highlight");
    assert.equal(await page.evaluate(`document.querySelector('#session-prompt')?.contains(document.activeElement)`), true, "focus returned to prompt editor after Save");
    assert.equal(await page.evaluate(`snippetsFixture.held.items.some(i => i.scope === 'global' && i.title === 'Renamed global' && i.shortcut === 1)`), true, "snippet saved to chosen scope");
    assert.equal(await page.evaluate(`snippetsFixture.held.items.find(i => i.id === 'global-review')?.shortcut`), null, "displaced same-scope snippet lost shortcut");
    assert.equal(await page.evaluate(`snippetsFixture.held.items.find(i => i.id === 'proj-review')?.shortcut`), 1, "other scope shortcut untouched");
    assert.equal(await page.evaluate(`snippetsFixture.held.saveCalls.at(-1)?.replaceShortcut`), true, "save passed replaceShortcut: true");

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
    await page.evaluate(`snippetsFixture.setExpanded(true, false); true`);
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

    // Editable ExpandedPromptEditor supports QuickCreateBar confirmation and Escape only cancels the bar without closing the dialog.
    const savesBeforeExpanded = await page.evaluate<number>(`snippetsFixture.held.saveCalls.length`);
    await page.evaluate(`snippetsFixture.setExpanded(true, true); true`);
    await page.until(`document.querySelector('.expanded-prompt-dialog[open] .monaco-editor')`, "editable expanded prompt mounted");
    await page.evaluate(`snippetsFixture.selectExpandedRange(0, 5); true`);
    await page.evaluate(expandedKey({ key: "6", code: "Digit6", ctrlKey: true, shiftKey: true }));
    await page.until(`document.querySelector('.expanded-prompt-dialog .snippet-quick-bar')`, "quick-create bar opened in expanded editor");
    assert.equal(await page.evaluate<number>(`snippetsFixture.held.saveCalls.length`), savesBeforeExpanded, "no save before confirmation in expanded editor");
    await page.evaluate(`document.activeElement.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true })); true`);
    await page.until(`!document.querySelector('.expanded-prompt-dialog .snippet-quick-bar') && document.querySelector('.expanded-prompt-dialog[open]')`, "Escape only cancelled QuickCreateBar, keeping expanded editor open");
    assert.equal(await page.evaluate<number>(`snippetsFixture.held.saveCalls.length`), savesBeforeExpanded, "cancelled expanded quick-create made 0 save calls");
    await page.evaluate(expandedKey({ key: "Escape" }));
    await page.until(`!document.querySelector('.expanded-prompt-dialog')`, "second Escape closed expanded prompt");

    // A project switch cancels an unconfirmed quick-create draft cleanly without saving.
    const savesBeforeSwitch = await page.evaluate<number>(`snippetsFixture.held.saveCalls.length`);
    await page.evaluate(`snippetsFixture.selectRange(0, 5); document.querySelector('#session-prompt').dispatchEvent(new KeyboardEvent('keydown', { key: '7', code: 'Numpad7', ctrlKey: true, altKey: true, bubbles: true, cancelable: true })); true`);
    await page.until(`document.querySelector('.snippet-quick-bar')`, "alternate quick-create shortcut");
    await page.evaluate(`snippetsFixture.setProjectId('second'); true`);
    await page.until(`!document.querySelector('.snippet-quick-bar') && !document.querySelector('.snippet-marked')`, "project switch clears pending draft");
    assert.equal(await page.evaluate<number>(`snippetsFixture.held.saveCalls.length`), savesBeforeSwitch, "project switch never silently saved");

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
