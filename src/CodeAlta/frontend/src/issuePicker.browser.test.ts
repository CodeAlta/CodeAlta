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

test("issues checked in the picker opened by the attach menu are attached, and # inserts issues, tasks, plans and sessions", { skip: !browserExecutable, timeout: testLimit(60_000) }, async () => {
  const root = await mkdtemp(join(tmpdir(), "codealta-issue-picker-"));
  let browser: ReturnType<typeof spawn> | undefined;
  let socket: WebSocket | undefined;
  try {
    await build({ entryPoints: [fileURLToPath(new URL("./issuePicker.mount.tsx", import.meta.url))], outfile: join(root, "fixture.js"), bundle: true, platform: "browser", format: "iife",
      loader: { ".css": "empty", ".svg": "dataurl" }, plugins: [{ name: "isolated-issue-picker", setup(bundle) {
        bundle.onResolve({ filter: /^#neoastra$/ }, () => ({ path: fileURLToPath(new URL("./issuePicker.neoastra.mount.ts", import.meta.url)) }));
      } }] });
    await writeFile(join(root, "style.css"), await readFile(new URL("../node_modules/@blueprintjs/core/lib/css/blueprint.css", import.meta.url), "utf8")
      + await readFile(new URL("./style.css", import.meta.url), "utf8"));
    const page = join(root, "fixture.html");
    await writeFile(page, '<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="style.css"></head><body><div id="root"></div><script src="fixture.js"></script></body></html>');
    browser = spawn(browserExecutable!, [...browserBaseArgs, `--user-data-dir=${join(root, "profile")}`, "--remote-debugging-port=0", "about:blank"], { stdio: ["ignore", "ignore", "pipe"], windowsHide: true });
    const port = await waitForBrowserPort(join(root, "profile"), browser);
    const pages: { type?: string; webSocketDebuggerUrl?: string }[] = await (await fetch(`http://127.0.0.1:${port}/json/list`, { signal: AbortSignal.timeout(testLimit(10_000)) })).json();
    socket = new WebSocket(pages.find(value => value.type === "page")!.webSocketDebuggerUrl!);
    await new Promise<void>((resolve, reject) => { socket!.addEventListener("open", () => resolve(), { once: true }); socket!.addEventListener("error", () => reject(Error("browser unavailable")), { once: true }); });
    let sequence = 0;
    const command = (method: string, params: object = {}) => new Promise<{ result?: { value?: unknown }; exceptionDetails?: unknown }>((resolve, reject) => {
      const id = ++sequence, timer = setTimeout(() => reject(Error(testLimitRanOut(devToolsAnswerLimit, `the answer to ${method}`))), devToolsAnswerLimit);
      const receive = (event: MessageEvent) => {
        const message = JSON.parse(String(event.data)); if (message.id !== id) return;
        socket!.removeEventListener("message", receive); clearTimeout(timer);
        if (message.error) reject(Error(`${method}: ${JSON.stringify(message.error)}`)); else resolve(message.result ?? {});
      };
      socket!.addEventListener("message", receive); socket!.send(JSON.stringify({ id, method, params }));
    });
    const evaluate = async (expression: string) => {
      const value = await command("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
      assert.equal(value.exceptionDetails, undefined, JSON.stringify(value.exceptionDetails)); return value.result?.value;
    };
    // The page waits until what is asked holds, or gives up: the focus is taken a moment after the question is shown.
    const until = (condition: string) => evaluate(`new Promise(resolve => { const end = Date.now() + ${pageWaitLimit}; (function check() {
      if (${condition}) resolve(true); else if (Date.now() > end) resolve(false); else setTimeout(check, 20); })(); })`);
    const key = async (key: string, code: string, virtual: number, modifiers = 0) => {
      await command("Input.dispatchKeyEvent", { type: "keyDown", key, code, windowsVirtualKeyCode: virtual, modifiers });
      await command("Input.dispatchKeyEvent", { type: "keyUp", key, code, windowsVirtualKeyCode: virtual, modifiers });
    };
    const shiftEnter = () => key("Enter", "Enter", 13, 8);
    // Text as the keyboard types it: a `#` is a key (Shift+3) that the picker sees, the rest is inserted as a whole.
    const typed = async (text: string) => {
      const parts = text.split("#");
      for (const [index, part] of parts.entries()) {
        if (part) await command("Input.insertText", { text: part });
        if (index < parts.length - 1) {
          await command("Input.dispatchKeyEvent", { type: "keyDown", key: "#", code: "Digit3", windowsVirtualKeyCode: 51, modifiers: 8, text: "#" });
          await command("Input.dispatchKeyEvent", { type: "keyUp", key: "#", code: "Digit3", windowsVirtualKeyCode: 51, modifiers: 8 });
        }
      }
    };
    const dialog = "document.querySelector('dialog[open].reference-palette')";
    const attached = "document.querySelector('#attached').textContent";
    const prompt = "document.querySelector('#prompt').value";
    await command("Page.enable");
    await command("Emulation.setFocusEmulationEnabled", { enabled: true });
    await command("Emulation.setDeviceMetricsOverride", { width: 900, height: 650, deviceScaleFactor: 1, mobile: false });
    await command("Page.navigate", { url: pathToFileURL(page).href });
    assert.equal(await until("document.querySelector('#attach')"), true);

    // Add issues: the picker opens at once, two issues are checked, Enter attaches them and leaves the text as it is.
    await evaluate("document.querySelector('#prompt').value = ''; document.querySelector('#attach').click()");
    assert.equal(await until(`${dialog} && document.querySelectorAll('.issue-row').length === 3`), true, "the picker lists the issues");
    const action = "document.querySelector('.reference-actions .bp6-intent-primary')?.textContent";
    assert.equal(await until(`${action} === 'Attach issueEnter'`), true, "the button says what Enter does");
    // Shift+Enter checks the issue and moves to the next one.
    await shiftEnter();
    await shiftEnter();
    assert.equal(await until("document.querySelectorAll('.issue-row[aria-checked=\"true\"]').length === 2"), true, "two issues are checked");
    // A click on a box, with the mouse, checks its issue once and leaves the picker open; another click unchecks it.
    const box = await evaluate("(() => { const r = document.querySelectorAll('.issue-row .issue-check .bp6-control-indicator')[2].getBoundingClientRect(); return [r.x + r.width / 2, r.y + r.height / 2]; })()") as [number, number];
    const click = async () => {
      for (const type of ["mousePressed", "mouseReleased"]) await command("Input.dispatchMouseEvent", { type, x: box[0], y: box[1], button: "left", clickCount: 1 });
    };
    await click();
    assert.equal(await until("document.querySelectorAll('.issue-row[aria-checked=\"true\"]').length === 3"), true, "the mouse checks the third issue");
    assert.equal(await evaluate(`!!${dialog}`), true, "checking does not choose the row");
    await click();
    assert.equal(await until("document.querySelectorAll('.issue-row[aria-checked=\"true\"]').length === 2"), true, "a second click unchecks it");
    assert.equal(await until(`${action} === 'Attach 2 issuesEnter'`), true, "the button counts the checked issues");
    // A click on a row, beside its box, checks it too; another click unchecks it.
    await evaluate("document.querySelectorAll('.issue-row .issue-title')[2].click()");
    assert.equal(await until("document.querySelectorAll('.issue-row[aria-checked=\"true\"]').length === 3"), true, "a click on the row checks it");
    await evaluate("document.querySelectorAll('.issue-row .issue-title')[2].click()");
    assert.equal(await until("document.querySelectorAll('.issue-row[aria-checked=\"true\"]').length === 2"), true, "a second click on the row unchecks it");
    // A press outside the window keeps it, with the issues checked.
    for (const type of ["mousePressed", "mouseReleased"]) await command("Input.dispatchMouseEvent", { type, x: 4, y: 640, button: "left", clickCount: 1 });
    await new Promise(resolve => setTimeout(resolve, 200));
    assert.equal(await evaluate(`!!${dialog} && document.querySelectorAll('.issue-row[aria-checked=\"true\"]').length === 2`), true, "checked issues survive a press outside");
    // The button attaches them, as Enter does.
    await evaluate("document.querySelector('.reference-actions .bp6-intent-primary').click()");
    assert.equal(await until(`!${dialog}`), true);
    // The window is closed when the issues are handed over: the prompt of a new session refuses them under a modal window.
    assert.equal(await evaluate("document.querySelector('#refused').textContent"), "0", "no modal window is open when the issues are attached");
    assert.equal(await evaluate(attached), "1,2");
    assert.equal(await evaluate(prompt), "", "attaching does not write in the prompt");

    // A picker shown again after a Send does not open by itself for the request it already handled.
    await evaluate("document.querySelector('#remount').click()");
    await new Promise(resolve => setTimeout(resolve, 400));
    assert.equal(await evaluate(`!!${dialog}`), false, "the picker stays closed after it is shown again");

    // # in the prompt opens it to insert: the issues, the tasks and the plans, the most recent first; the sessions are a key away.
    const kinds = "Array.from(document.querySelectorAll('.reference-item'), row => row.getAttribute('data-kind')).join(',')";
    const pressed = "Array.from(document.querySelectorAll('.reference-kind[aria-pressed=\"true\"]'), button => button.getAttribute('data-kind')).join(',')";
    const reopen = async (text: string) => {
      await evaluate("{ const area = document.querySelector('#prompt'); area.focus(); area.setSelectionRange(area.value.length, area.value.length); }");
      await typed(text);
    };
    await evaluate("document.querySelector('#prompt').focus()");
    await typed("fix #");
    assert.equal(await until(`${dialog} && document.querySelectorAll('.reference-item').length === 5`), true, "# opens the picker");
    assert.equal(await evaluate(kinds), "task,issue,issue,issue,plan", "mixed, the most recent first");
    assert.equal(await evaluate(pressed), "issue,task,plan", "the sessions are not shown at first");
    // Inserting picks one row: no box, no button, Enter or a click inserts it at once. A task is named by its short id, in code.
    assert.equal(await evaluate("document.querySelectorAll('.issue-check, .reference-actions').length"), 0, "no box and no button to insert");
    await key("Enter", "Enter", 13);
    assert.equal(await until(`!${dialog}`), true);
    assert.equal(await evaluate(prompt), "fix `p53b`");

    // Ctrl+4 shows the sessions too: the newest comes first, and is inserted as a link to the session.
    await reopen(" and #");
    assert.equal(await until(`${dialog} && document.querySelectorAll('.reference-item').length === 5`), true, "# opens the picker again");
    await key("4", "Digit4", 52, 2);
    const scopeSelect = "document.querySelector('select[aria-label=\"Session scope\"]')";
    const titles = "Array.from(document.querySelectorAll('.reference-item[data-kind=session] .issue-title'), cell => cell.lastChild.textContent).join(',')";
    const badges = "Array.from(document.querySelectorAll('.reference-origin'), badge => badge.textContent).join(',')";
    const nonSessions = "Array.from(document.querySelectorAll('.reference-item:not([data-kind=session]) .issue-title'), cell => cell.textContent).join(',')";
    const checkScope = async (choice: string, sessions: string, origins: string) => {
      assert.equal(await until(`${scopeSelect}?.value === '${choice}' && ${titles} === '${sessions}'`), true, choice);
      assert.equal(await evaluate(badges), origins);
      assert.equal(await evaluate(nonSessions), "Fix the parser,Issue 1,Issue 2,Issue 3,Release [plan]");
    };
    const changeScope = (choice: string) => evaluate(`{ const select = ${scopeSelect}; select.value = '${choice}'; select.dispatchEvent(new Event('change', { bubbles: true })); }`);
    await checkScope("repository", "Parser review,Release notes,Menu fix", "Repository,Frontend");
    assert.equal(await until("!document.querySelector('.reference-remote')"), true, "the current project’s issue search has settled");
    const issueSearchCount = await evaluate("window.issueSearches.length");
    await evaluate(`${scopeSelect}.focus()`);
    // On macOS arrow keys open the native `<select>` popup instead of immediately changing `.value`.
    if (process.platform === "darwin") {
      assert.equal(await evaluate(`${scopeSelect}.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowUp', code: 'ArrowUp', bubbles: true, cancelable: true }))`), true, "ReferencePicker leaves ArrowUp to the native select");
      await changeScope("project");
    } else {
      await key("ArrowUp", "ArrowUp", 38);
    }
    await checkScope("project", "Parser review", "");
    await evaluate("document.querySelector('.reference-search input').focus()");
    await changeScope("repository");
    await checkScope("repository", "Parser review,Release notes,Menu fix", "Repository,Frontend");
    await changeScope("space");
    await checkScope("space", "Parser review,Release notes,Menu fix,Private review,Chat review", "Repository,Frontend,Private,Chats");
    await changeScope("all");
    await checkScope("all", "Parser review,Release notes,Menu fix,Private review,Chat review,Other review", "Repository,Frontend,Private,Chats,Other");
    await changeScope("project");
    await checkScope("project", "Parser review", "");
    assert.equal(await evaluate("window.issueSearches.length"), issueSearchCount, "changing session scopes never searches another issue tracker");
    assert.equal(await evaluate(pressed), "issue,task,plan,session");
    await key("Enter", "Enter", 13);
    assert.equal(await until(`!${dialog}`), true);
    assert.equal(await evaluate(prompt), "fix `p53b` and [Parser review](session:s-run)");

    // Ctrl+Shift+1 shows the issues alone, and they stay so for the next #; a click on an issue inserts a link to it.
    await reopen(" #");
    assert.equal(await until(`${dialog} && document.querySelectorAll('.reference-item').length === 6`), true, "the kinds stay as they were left");
    assert.equal(await evaluate(`${scopeSelect}.value`), "project", "the scope survives reopening the picker");
    await key("!", "Digit1", 49, 2 | 8);
    assert.equal(await until(`${kinds} === 'issue,issue,issue'`), true, "Ctrl+Shift+1 shows the issues alone");
    await evaluate("document.querySelectorAll('.reference-item .issue-title')[1].click()");
    assert.equal(await until(`!${dialog}`), true, "a click on an issue inserts it");
    assert.equal(await evaluate(prompt), "fix `p53b` and [Parser review](session:s-run) [#2](https://github.com/owner/repo/issues/2)");

    // A toggle shows the plans alone with Alt+click; a plan is a link to its file, its title escaped.
    await reopen(" #");
    assert.equal(await until(`${dialog} && ${kinds} === 'issue,issue,issue'`), true);
    await evaluate("document.querySelector('.reference-kind[data-kind=\"plan\"]').dispatchEvent(new MouseEvent('click', { bubbles: true, altKey: true }))");
    assert.equal(await until(`${kinds} === 'plan'`), true, "Alt+click shows the plans alone");
    await key("Enter", "Enter", 13);
    assert.equal(await until(`!${dialog}`), true);
    assert.equal(await evaluate(prompt), "fix `p53b` and [Parser review](session:s-run) [#2](https://github.com/owner/repo/issues/2) [Release \\[plan\\]](.alta/plans/2026-10-01-release.md)");
    assert.equal(await evaluate(attached), "1,2", "nothing more is attached");

    // The number of a known issue and a space close the picker and stay in the prompt as typed.
    await evaluate("{ const area = document.querySelector('#prompt'); area.value = ''; area.dispatchEvent(new Event('input', { bubbles: true })); area.focus(); }");
    await typed("see #");
    assert.equal(await until(`${dialog} && document.querySelectorAll('.reference-item').length > 0`), true, "# opens the picker");
    await command("Input.insertText", { text: "42" });
    await key(" ", "Space", 32);
    assert.equal(await until(`!${dialog}`), true, "digits and a space close the picker");
    assert.equal(await evaluate(prompt), "see #42 ");
    assert.equal(await evaluate("document.querySelector('#prompt').selectionStart"), 8, "the caret goes on after the space");
    // A full stop ends it as well, without a space.
    await evaluate("{ const area = document.querySelector('#prompt'); area.value = ''; area.dispatchEvent(new Event('input', { bubbles: true })); area.focus(); }");
    await typed("see #");
    assert.equal(await until(dialog), true);
    await command("Input.insertText", { text: "7" });
    await key(".", "Period", 190);
    assert.equal(await until(`!${dialog}`), true, "digits and a full stop close the picker");
    await new Promise(resolve => setTimeout(resolve, 300));
    assert.equal(await evaluate(`!!${dialog}`), false, "the picker does not open again for #7.");
    assert.equal(await evaluate(prompt), "see #7.");
    await command("Input.insertText", { text: " " });
    // Words may be a real search: a space is part of the query.
    await typed("and #");
    assert.equal(await until(dialog), true);
    await command("Input.insertText", { text: "crash" });
    await key(" ", "Space", 32);
    assert.equal(await evaluate(`!!${dialog}`), true, "a space after words does not close the picker");
    await key("Escape", "Escape", 27);
    assert.equal(await until(`!${dialog}`), true);

    // A space or `#` immediately after `#` (empty query) closes the picker and keeps literal `# ` or `##` in the prompt.
    await evaluate("{ const area = document.querySelector('#prompt'); area.value = ''; area.dispatchEvent(new Event('input', { bubbles: true })); area.focus(); }");
    await typed("#");
    assert.equal(await until(dialog), true, "# at start of prompt opens the picker");
    await key(" ", "Space", 32);
    assert.equal(await until(`!${dialog} && ${prompt} === '# '`), true, "space right after # closes picker and writes '# '");
    await command("Input.insertText", { text: "Heading" });
    assert.equal(await evaluate(prompt), "# Heading");
    await typed(" item #");
    assert.equal(await until(dialog), true, "# after space opens the picker");
    await key(" ", "Space", 32);
    assert.equal(await until(`!${dialog} && ${prompt} === '# Heading item # '`), true, "space right after mid-prompt # closes picker");
    await evaluate("{ const area = document.querySelector('#prompt'); area.value = ''; area.dispatchEvent(new Event('input', { bubbles: true })); area.focus(); }");
    await typed("#");
    assert.equal(await until(dialog), true);
    await typed("#");
    assert.equal(await until(`!${dialog} && ${prompt} === '##'`), true, "second # closes picker for Markdown headings");
    await command("Input.insertText", { text: " Subheading" });
    assert.equal(await evaluate(`!${dialog} && ${prompt} === '## Subheading'`), true);
    // Typing # then space or # right before existing text preserves the existing word.
    await evaluate("{ const area = document.querySelector('#prompt'); area.value = 'Title'; area.dispatchEvent(new Event('input', { bubbles: true })); area.focus(); area.setSelectionRange(0, 0); }");
    await typed("#");
    assert.equal(await until(dialog), true);
    await key(" ", "Space", 32);
    assert.equal(await until(`!${dialog} && ${prompt} === '# Title'`), true, "space after # before existing text preserves the word");
    await evaluate("{ const area = document.querySelector('#prompt'); area.value = 'Title'; area.dispatchEvent(new Event('input', { bubbles: true })); area.focus(); area.setSelectionRange(0, 0); }");
    await typed("#");
    assert.equal(await until(dialog), true);
    await typed("#");
    assert.equal(await until(`!${dialog} && ${prompt} === '##Title'`), true, "second # before existing text preserves the word");

    // Pasted text ending in a token does not open the picker, not even at the key-up that ends the paste.
    await evaluate("{ const area = document.querySelector('#prompt'); area.value = ''; area.dispatchEvent(new Event('input', { bubbles: true })); area.focus(); }");
    await evaluate("{ const area = document.querySelector('#prompt'); area.dispatchEvent(new Event('paste', { bubbles: true })); document.execCommand('insertText', false, 'see #test'); }");
    await key("v", "KeyV", 86, 2);
    await new Promise(resolve => setTimeout(resolve, 400));
    assert.equal(await evaluate(`!!${dialog}`), false, "a paste does not open the picker");
    assert.equal(await evaluate(prompt), "see #test");
    // Typing a new # afterwards opens it as usual.
    await typed(" #");
    assert.equal(await until(`${dialog} && document.querySelectorAll('.reference-item').length > 0`), true, "a typed # opens the picker after a paste");
    await key("Escape", "Escape", 27);
    assert.equal(await until(`!${dialog}`), true);

    // A token that arrives without its # typed is text: a suggestion taken or a draft shown (inserted whole, then the key that
    // took it comes up), and a deletion that leaves the caret after one.
    await evaluate("{ const area = document.querySelector('#prompt'); area.value = ''; area.dispatchEvent(new Event('input', { bubbles: true })); area.focus(); }");
    await command("Input.insertText", { text: "Review PR #123" });
    await key("ArrowRight", "ArrowRight", 39);
    await new Promise(resolve => setTimeout(resolve, 400));
    assert.equal(await evaluate(`!!${dialog}`), false, "a suggestion that ends with a #123 does not open the picker");
    await command("Input.insertText", { text: "4" });
    await key("Backspace", "Backspace", 8);
    await new Promise(resolve => setTimeout(resolve, 400));
    assert.equal(await evaluate(`!!${dialog}`), false, "a deletion that leaves the caret after a #123 does not open it");
    assert.equal(await evaluate(prompt), "Review PR #123");
    await typed(" #");
    assert.equal(await until(`${dialog} && document.querySelectorAll('.reference-item').length > 0`), true, "a typed # opens the picker again");
    await key("Escape", "Escape", 27);
    assert.equal(await until(`!${dialog}`), true);
    // A # pressed while the timeline has the focus is given to the prompt, which sees no key: the request to type it counts as one.
    await command("Input.insertText", { text: " " });
    await evaluate("document.querySelector('#prompt').dispatchEvent(new CustomEvent('codealta:prompt-type', { detail: '#', cancelable: true }))");
    await command("Input.insertText", { text: "#" });
    assert.equal(await until(`${dialog} && document.querySelectorAll('.reference-item').length > 0`), true, "a # typed from outside the prompt opens the picker");

    // Closed issues are left out until asked for: the host is told so, and Ctrl+I asks for them.
    const issueRows = "document.querySelectorAll('.reference-item[data-kind=\"issue\"]').length";
    const lastSearch = "JSON.stringify(window.issueSearches.at(-1))";
    await key("!", "Digit1", 49, 2 | 8);
    assert.equal(await until(`${issueRows} === 3 && !document.querySelector('.reference-remote')`), true, "the open issues are listed");
    assert.equal(await evaluate(lastSearch), '{"includeClosed":false,"cursor":null,"query":""}', "closed issues are not asked for at first");
    await key("i", "KeyI", 73, 2);
    assert.equal(await until(`${issueRows} === 4`), true, "Ctrl+I lists the closed issue too");
    assert.equal(await evaluate(lastSearch), '{"includeClosed":true,"cursor":null,"query":""}');
    // While the service answers, a row above the list names it, and the issues found before stay; the page that follows
    // is asked for as long as the list is not filled, and its issues come under the others.
    await evaluate("window.issueDelay = 500; window.issuePages = true");
    await key("i", "KeyI", 73, 2);
    assert.equal(await until("document.querySelector('.reference-remote')?.textContent === 'Loading issues from GitHub…'"), true, "the list says that the issues are loading");
    assert.equal(await evaluate(`${issueRows} > 0`), true, "the issues found before stay while the service answers");
    assert.equal(await until(`${issueRows} === 5 && !document.querySelector('.reference-remote')`), true, "the second page is added to the first");
    assert.equal(await evaluate(lastSearch), '{"includeClosed":false,"cursor":"page-2","query":""}', "the next page is asked with the cursor of the first");
    assert.equal(await evaluate("Array.from(document.querySelectorAll('.reference-item .issue-number'), cell => cell.textContent).join(',')"), "#1,#2,#3,#8,#7");
    await command("Page.navigate", { url: pathToFileURL(page).href + "?project=private" });
    assert.equal(await until("document.querySelector('#prompt') && !document.querySelector('dialog[open]')"), true);
    await reopen("#");
    assert.equal(await until(dialog), true);
    await key("$", "Digit4", 52, 2 | 8);
    assert.equal(await until(`${scopeSelect}?.value === 'project' && ${titles} === 'Private review'`), true, "a folder-isolated project starts alone");
    await command("Browser.close").catch(() => { });
  } finally {
    socket?.close();
    await endBrowser(browser);
    await rm(root, { recursive: true, force: true, maxRetries: 8, retryDelay: 100 });
  }
});
