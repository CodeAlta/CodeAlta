import assert from "node:assert/strict";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { build, type Plugin } from "esbuild";
import { edge, withCanvas } from "../statistics/browserHarness";
import { testLimit } from "../testTime";

const editorWorker: Plugin = { name: "editor-worker", setup(bundle) {
  bundle.onResolve({ filter: /^monaco-editor\/.*\?worker$/ }, args => ({ path: args.path, namespace: "fixture-worker" }));
  bundle.onLoad({ filter: /.*/, namespace: "fixture-worker" }, async () => {
    const worker = await build({ entryPoints: [fileURLToPath(new URL("../../node_modules/monaco-editor/esm/vs/editor/editor.worker.js", import.meta.url))],
      bundle: true, platform: "browser", format: "iife", write: false });
    return { loader: "js", contents: `export default class extends Worker { constructor() {
      const url=URL.createObjectURL(new Blob([${JSON.stringify(worker.outputFiles[0].text)}],{type:"text/javascript"}));
      super(url); URL.revokeObjectURL(url);
    } }` };
  });
} };
const options = { entry: "../monaco/deadKeys.mount.tsx", fixture: "deadKeysFixture", styles: ["../shellCommands/shellCommands.css"], width: 900, height: 400, plugins: [editorWorker] } as const;

// The production prompt without EditContext, as in the web view of Linux and macOS, and the compositions of the browser.
test("a dead key leaves the line and the caret of the prompt in place, and an input method gets its text area", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.command("Emulation.setFocusEmulationEnabled", { enabled: true });
    if (await page.evaluate("!!window.EditContext")) {
      await page.until('document.querySelector("#session-prompt .native-edit-context")', "the native EditContext");
      await page.evaluate("deadKeysFixture.caretAtEnd()");
      await page.command("Input.imeSetComposition", { text: "´", selectionStart: 1, selectionEnd: 1 });
      assert.equal(await page.evaluate('!!document.querySelector("[data-dead-key]")'), false);
      await page.command("Input.insertText", { text: "é" });
      await page.until('document.querySelector("#session-prompt .view-line")?.textContent === "café"', "the native EditContext commit");
    }
    await page.command("Page.addScriptToEvaluateOnNewDocument", { source: "delete window.EditContext" });
    await page.command("Page.reload");
    await page.until("window.deadKeysFixture?.ready()", "the prompt that types through a text area");
    await page.evaluate("deadKeysFixture.caretAtEnd()");
    type State = Readonly<{ value: string; line: string; area: boolean; caret: boolean; deadKey: boolean }>;
    const compose = (text: string) => page.command("Input.imeSetComposition", { text, selectionStart: text.length, selectionEnd: text.length });
    const shows = async (expected: Partial<State>, what: string) => {
      await page.until(`Object.entries(${JSON.stringify(expected)}).every(([key, value]) => deadKeysFixture.state()[key] === value)`, what)
        .catch(async (error: Error) => { throw new Error(`${error.message}\n${JSON.stringify(await page.evaluate("deadKeysFixture.state()"))}`); });
    };

    // The dead key, then its letter.
    await compose("´");
    await shows({ value: "caf´", line: "caf´", area: false, caret: true }, "the accent that waits, in the line and before its caret");
    await page.command("Input.insertText", { text: "é" });
    await shows({ value: "café", line: "café", area: false }, "the letter with its accent");

    // An input method: what it converts is shown in its text area, on the background of the prompt.
    for (const inShell of [false, true]) {
      await page.evaluate(`deadKeysFixture.shell(${inShell})`);
      await page.until(`document.querySelector("#session-prompt").hasAttribute("data-shell") === ${inShell}`, "the prompt of a shell");
      await compose("k");
      await shows({ area: true, caret: false }, "the text area of an input method");
      const { area, prompt } = await page.evaluate<{ area: string; prompt: string }>("deadKeysFixture.backgrounds()");
      assert.equal(area, prompt, inShell ? "in a shell" : "in a prompt");
      await compose("");
      await shows({ value: "café", area: false }, "the prompt once the input method gave up");
    }

    // CJK IME punctuation, prolonged sound mark, and digits keep the IME text area instead of entering dead-key mode.
    await page.evaluate("deadKeysFixture.shell(false)");
    for (const text of ["「", "ー", "1", "か", "中", "한", "゛", "＾"]) {
      await compose(text);
      assert.equal(await page.evaluate("deadKeysFixture.state().deadKey"), false, `IME text area for ${text}`);
      await shows({ area: true, caret: false }, `IME text area for ${text}`);
      await compose("");
      await shows({ value: "café", area: false, deadKey: false }, `IME cleared after ${text}`);
    }

    // A letter (as in the macOS accent picker) or an IME conversion is not a dead key, even on a later accent.
    await compose("e");
    await compose("´");
    assert.equal(await page.evaluate("deadKeysFixture.state().deadKey"), false);
    await compose("");
    await shows({ value: "café", area: false }, "the letter conversion cancelled");

    // A nested input inside the editor host (such as the Find widget) is left untouched.
    assert.deepEqual(await page.evaluate("deadKeysFixture.nestedInputComposes()"), { flagged: false, ended: true });

    // WebKitGTK: the dead key ends with no text, and its letter comes after. No frame shows the line without both.
    const step = (call: string) => page.evaluate(`deadKeysFixture.webKitDeadKey.${call}`);
    const frames = () => page.evaluate("new Promise(done => requestAnimationFrame(() => requestAnimationFrame(() => done(true))))");
    await page.evaluate("deadKeysFixture.shell(false)");
    await page.evaluate("deadKeysFixture.caretAtEnd()");
    await step(`press("'")`);
    await shows({ line: "café'", area: false, caret: true }, "the accent that waits");
    await step("end()");
    await frames();
    assert.equal((await page.evaluate<State>("deadKeysFixture.state()")).line, "café'", "the accent stays until its letter comes");
    await step(`letter("à")`);
    await shows({ value: "caféà", line: "caféà", area: false, caret: true }, "the letter in the place of the accent");

    // Given up (Escape, Backspace): no letter comes, the accent goes away, and the next key types as usual.
    await step(`press("'")`);
    await step("end()");
    await shows({ value: "caféà", line: "caféà", area: false, caret: true }, "the line once the dead key was given up");
    await page.command("Input.insertText", { text: "x" });
    await shows({ value: "caféàx", line: "caféàx" }, "the next key");

    // GTK commits both characters for an uncomposable pair, just the sign for Space, and a single result for Compose.
    await page.evaluate(`(() => {
      const key = deadKeysFixture.webKitDeadKey;
      key.press("'"); key.end(); key.letter("'t");
      key.press("'"); key.end(); key.letter("'");
      key.press("·"); key.update("o"); key.end();
    })()`);
    assert.equal(await page.evaluate("deadKeysFixture.state().deadKey"), true, "Compose still waits after a letter");
    await step('letter("œ")');
    const committed = "caféàx't'œ";
    await shows({ value: committed, line: committed, deadKey: false }, "all three commits exactly once");
    for (const [key, sign] of [["Escape", "\u00a0\u0307"], ["Backspace", "°"]]) {
      await step(`press("${sign}")`);
      assert.equal(await page.evaluate("deadKeysFixture.state().deadKey"), true, `GTK's dead key: ${sign}`);
      await page.evaluate(`deadKeysFixture.webKitDeadKey.end(); deadKeysFixture.webKitDeadKey.cancel("${key}")`);
      assert.equal(await page.evaluate("deadKeysFixture.state().value"), committed, key);
    }
    assert.deepEqual(await page.evaluate("deadKeysFixture.switchModel()"), { original: committed, flagged: false });
    await page.evaluate("deadKeysFixture.caretAtEnd()");

    // Losing focus while a dead key waits without compositionend clears dead-key mode and hides the caret.
    await step(`press("'")`);
    await shows({ deadKey: true, caret: true }, "the accent before blur");
    await page.evaluate("deadKeysFixture.blur()");
    await shows({ deadKey: false, caret: false }, "dead-key state cleared on blur");
  }, options);
});
