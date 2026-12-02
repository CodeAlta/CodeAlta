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

const dialog = "document.querySelector('dialog.session-browser[open]')";
const titles = `[...${dialog}.querySelectorAll('.session-browser-name')].map(cell=>cell.textContent)`;
const box = (title: string) => `${dialog}.querySelector('input[aria-label="Select ${title}"]')`;
const all = `${dialog}.querySelector('input[aria-label="Select every session shown"]')`;
const checkedTitles = `[...${dialog}.querySelectorAll('.session-browser-results input[aria-label^="Select "]:not([aria-label="Select every session shown"])')].filter(input=>input.checked).map(input=>input.getAttribute('aria-label').slice(7))`;
const status = `${dialog}.querySelector('.checked-footer [role=status]')?.textContent`;

// The page of the fixture in a browser of its own; `close` ends the browser and removes its files.
async function openFixture() {
  const root = await mkdtemp(join(tmpdir(), "codealta-checked-sessions-"));
  let browser: ReturnType<typeof spawn> | undefined;
  let socket: WebSocket | undefined;
  const close = async () => {
    socket?.close();
    await endBrowser(browser);
    await rm(root, { recursive: true, force: true, maxRetries: 8, retryDelay: 100 });
  };
  try {
    await build({ entryPoints: [fileURLToPath(new URL("./checkedSessions.mount.tsx", import.meta.url))], outfile: join(root, "fixture.js"), bundle: true, platform: "browser", format: "iife" });
    await writeFile(join(root, "style.css"), await readFile(new URL("../../node_modules/@blueprintjs/core/lib/css/blueprint.css", import.meta.url), "utf8")
      + await readFile(new URL("../../node_modules/@blueprintjs/table/lib/css/table.css", import.meta.url), "utf8")
      + await readFile(new URL("../style.css", import.meta.url), "utf8"));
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
    await command("Page.navigate", { url: pathToFileURL(page).href });
    assert.equal(await wait("window.checkedFixture"), true);
    return { command, evaluate, wait, close };
  } catch (error) {
    await close();
    throw error;
  }
}

test("sessions checked in the saved sessions are archived, restored and deleted together, the deepest first, never without the sessions below them",
  { skip: !browserExecutable, timeout: testLimit(180_000) }, async () => {
  const { evaluate, wait, close } = await openFixture();
  try {
    const archivedButton = `${dialog}.querySelector('.session-browser-archived')`;
    const footerButton = (text: string) => `[...${dialog}.querySelectorAll('.session-browser-footer button')].find(button=>button.textContent===${JSON.stringify(text)})`;
    const confirm = "document.querySelector('.confirm-form')";
    const state = <T,>(name: string) => evaluate<T>(`checkedFixture.state.${name}`);
    const shiftClick = (title: string) => `${box(title)}.dispatchEvent(new MouseEvent('click',{bubbles:true,shiftKey:true}))`;

    // The sessions of the project as a tree, the newest first, each with a box; nothing checked, the usual footer.
    await evaluate("checkedFixture.show()");
    assert.equal(await wait(`${dialog} && ${titles}.length===4`), true);
    assert.deepEqual(await evaluate(titles), ["Write the tests", "Review the parser", "Check the lexer", "Plan the release"], "Check the lexer is under the session it comes from.");
    assert.equal(await evaluate(`[...${dialog}.querySelectorAll('.session-browser-title-cell')].map(cell=>parseFloat(cell.style.paddingInlineStart)||0).join()`), "0,0,18,0");
    assert.equal(await evaluate(`!!${footerButton("Open")}`), true);

    // A click checks one; a Shift-click the rows down to it, and the sessions below them; the footer says how many.
    await evaluate(`${box("Write the tests")}.click()`);
    assert.equal(await wait(`${status}==='1 selected'`), true);
    await evaluate(shiftClick("Review the parser"));
    assert.equal(await wait(`${status}==='3 selected'`), true);
    assert.deepEqual(await evaluate(checkedTitles), ["Write the tests", "Review the parser", "Check the lexer"]);
    assert.equal(await evaluate(`${all}.indeterminate`), true);
    assert.equal(await evaluate(`!!${footerButton("Archive 3")} && !!${footerButton("Delete 3…")}`), true);
    // Unchecking a child unchecks the session above it, which is no longer checked whole; checking its last child checks it again.
    await evaluate(`${box("Check the lexer")}.click()`);
    assert.equal(await wait(`${status}==='1 selected'`), true);
    assert.deepEqual(await evaluate(checkedTitles), ["Write the tests"]);
    await evaluate(`${box("Check the lexer")}.click()`);
    assert.equal(await wait(`${status}==='3 selected' && ${box("Review the parser")}.checked && !${box("Review the parser")}.indeterminate`), true);
    // The box of the header checks every session shown, then none.
    await evaluate(`${all}.click()`);
    assert.equal(await wait(`${status}==='4 selected'`), true);
    await evaluate(`${all}.click()`);
    assert.equal(await wait(`!${status} && !!${footerButton("Open")}`), true);

    // A search shows what it finds with the sessions it belongs to, grayed; it keeps what is checked.
    await evaluate(`${box("Plan the release")}.click()`);
    await evaluate(`(()=>{const input=${dialog}.querySelector('input[type=search]');const set=Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set;set.call(input,'lexer');input.dispatchEvent(new Event('input',{bubbles:true}))})()`);
    assert.equal(await wait(`${titles}.length===2 && ${status}==='1 selected'`), true);
    assert.deepEqual(await evaluate(titles), ["Review the parser", "Check the lexer"]);
    assert.deepEqual(await evaluate(`[...${dialog}.querySelectorAll('.bp6-table-cell.session-browser-title')].map(cell=>cell.classList.contains('session-browser-context'))`), [true, false]);
    assert.match(await evaluate<string>(`${dialog}.querySelector('.session-browser-toolbar [role=status]').textContent`), /^1 of 1 sessions/);
    await evaluate(`(()=>{const input=${dialog}.querySelector('input[type=search]');const set=Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set;set.call(input,'review');input.dispatchEvent(new Event('input',{bubbles:true}))})()`);
    assert.equal(await wait(`${titles}.length===2`), true, "A match shows the sessions below it.");
    assert.deepEqual(await evaluate(`[...${dialog}.querySelectorAll('.bp6-table-cell.session-browser-title')].map(cell=>cell.classList.contains('session-browser-context'))`), [false, true]);
    await evaluate(`${footerButton("Clear selection")}.click()`);
    assert.equal(await wait(`!${status}`), true);

    // Plan has a child session in another project: it is kept. Tests goes, and its worktree is offered.
    await evaluate(`(()=>{const input=${dialog}.querySelector('input[type=search]');const set=Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set;set.call(input,'');input.dispatchEvent(new Event('input',{bubbles:true}))})()`);
    assert.equal(await wait(`${titles}.length===4`), true);
    await evaluate(`${box("Write the tests")}.click()`);
    await evaluate(`${box("Plan the release")}.click()`);
    await evaluate(`${footerButton("Delete 2…")}.click()`);
    assert.equal(await wait(confirm), true);
    assert.equal(await evaluate(`${dialog}.contains(${confirm})`), true, "The question opens in the modal window, not under it.");
    assert.match(await evaluate<string>(`${confirm}.textContent`), /Delete this session\?Write the testsIts history is deleted.*One of them has child sessions you did not select: it is kept\..*These sessions work in the worktree quiet-heron/s);
    assert.equal(await evaluate(`[...${confirm}.querySelectorAll('button')].some(button=>button.textContent==='Select their child sessions')`), false, "Its child is not in this list.");
    assert.equal(await wait(`document.activeElement?.textContent==='Cancel'`), true);
    assert.deepEqual(await state("checked"), [["tests"]]);
    await evaluate(`${confirm}.querySelector('input[type=checkbox]').click()`);
    await evaluate(`[...${confirm}.querySelectorAll('button')].find(button=>button.textContent==='Delete').click()`);
    assert.equal(await wait(`!${confirm}`), true);
    assert.deepEqual(await state("removed"), [["tests"]]);
    assert.deepEqual(await state("worktrees"), [["/trees/parser/quiet-heron"]]);
    // What was deleted is no longer checked; what was kept is.
    assert.equal(await wait(`${status}==='1 selected'`), true);
    await evaluate(`${footerButton("Clear selection")}.click()`);

    // Review is checked with its child: both go, the child first.
    await evaluate(`${box("Review the parser")}.click()`);
    assert.equal(await wait(`${status}==='2 selected'`), true);
    await evaluate(`${footerButton("Delete 2…")}.click()`);
    assert.equal(await wait(`${confirm}?.textContent.includes('Delete 2 sessions?')`), true);
    assert.doesNotMatch(await evaluate<string>(`${confirm}.textContent`), /you did not select/);
    // Counted, not named: no session of several matters more than the others.
    assert.equal(await evaluate(`!!${confirm}.querySelector('.confirm-subject')`), false);
    assert.doesNotMatch(await evaluate<string>(`${confirm}.textContent`), /Review the parser|Check the lexer/);
    assert.match(await evaluate<string>(`${confirm}.textContent`), /Delete 2 sessions\?Their history is deleted/);
    await evaluate(`[...${confirm}.querySelectorAll('button')].find(button=>button.textContent==='Delete').click()`);
    assert.equal(await wait(`!${confirm}`), true);
    assert.deepEqual((await state<string[][]>("removed"))[1], ["check", "review"]);

    // Archive archives the checked ones at once.
    await evaluate(`${box("Plan the release")}.click()`);
    await evaluate(`${footerButton("Archive 1")}.click()`);
    assert.equal(await wait(`!${status}`), true);
    assert.deepEqual(await state("archived"), [["plan"]]);

    // Under Archived, the checked ones are restored together; changing the view unchecks everything.
    await evaluate(`${box("Write the tests")}.click()`);
    await evaluate(`${archivedButton}.click()`);
    assert.equal(await wait(`${titles}.length===2 && !${status}`), true);
    await evaluate(`${all}.click()`);
    assert.equal(await wait(`${status}==='2 selected'`), true);
    await evaluate(`${footerButton("Restore 2")}.click()`);
    assert.equal(await wait(`!${status}`), true);
    assert.deepEqual(await state("restored"), [["old", "older"]]);
    assert.equal(await evaluate(`[...${dialog}.querySelectorAll('.app-window-body, .session-browser-results, .session-browser-footer, .session-browser-toolbar')].every(part=>part.scrollWidth<=part.clientWidth+1)`), true);

    // Twelve sessions: every row and every column of the table is drawn, the messages too, not only the first ones.
    await evaluate("checkedFixture.show(8)");
    assert.equal(await wait(`${dialog} && ${titles}.length===12`), true, await evaluate<string>(`String(${titles}.length)`));
    assert.equal(await wait(`${dialog}.querySelectorAll('.session-browser-results .bp6-table-cell.session-browser-messages').length===12`), true);
    assert.equal(await evaluate(`!!${dialog}.querySelector('button[data-column="messages"]')`), true);
  } finally {
    await close();
  }
});

// A hand presses, the page draws, then the hand lets go: what moved under the pointer in between gets no click.
test("a mouse checks the session whose box or cell it presses, and sorts and checks every session from the header, the rows staying where they are",
  { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const { command, evaluate, wait, close } = await openFixture();
  try {
    const rowHeight = 30;
    const scroller = `${dialog}.querySelector('.bp6-table-quadrant-main .bp6-table-quadrant-scroll-container')`;
    const scrollTop = () => evaluate<number>(`${scroller}.scrollTop`);
    // The height of the rows shown, below the header.
    const shown = () => evaluate<number>(`${scroller}.clientHeight-${scroller}.querySelector('.bp6-table-top-container').offsetHeight`);
    const selectedTitle = `${dialog}.querySelector('.session-browser-selected.session-browser-title .session-browser-name')?.textContent`;
    const title = (text: string) => `[...${dialog}.querySelectorAll('.session-browser-name')].find(name=>name.textContent===${JSON.stringify(text)})`;
    const cell = (text: string) => `${box(text)}.closest('.bp6-table-cell')`;
    // The header as it is shown, over the rows: the main part of the table draws one too, which scrolls away under it.
    const header = (selector: string) => `${dialog}.querySelector('.bp6-table-quadrant-top ${selector}')`;
    type Point = { x: number; y: number };
    // The center of the visible intersection of an element with the results area (so clipped rows stay clickable), moved by `dx` across.
    const point = (element: string, dx = 0) => evaluate<Point>(`(()=>{const el=(${element}), rect=el.getBoundingClientRect(), box=(${scroller}).getBoundingClientRect();
      const top=el.closest('.bp6-table-quadrant-top')?rect.top:Math.max(rect.top,box.top), bottom=el.closest('.bp6-table-quadrant-top')?rect.bottom:Math.min(rect.bottom,box.bottom);
      return {x:rect.left+rect.width/2+${dx},y:(top+bottom)/2}})()`);
    const under = (element: string, { x, y }: Point) => evaluate<boolean>(`(${element}).contains(document.elementFromPoint(${x},${y}))`);
    // A press and a release where the pointer is, with Shift (8) when asked, and a drawn page in between; the second click of a
    // double-click counts 2.
    const press = async ({ x, y }: Point, shift = false, clickCount = 1) => {
      const modifiers = shift ? 8 : 0;
      await command("Input.dispatchMouseEvent", { type: "mouseMoved", x, y, modifiers });
      await command("Input.dispatchMouseEvent", { type: "mousePressed", x, y, modifiers, button: "left", buttons: 1, clickCount });
      await evaluate("new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(()=>setTimeout(resolve,50))))");
      await command("Input.dispatchMouseEvent", { type: "mouseReleased", x, y, modifiers, button: "left", buttons: 0, clickCount });
    };
    const doubleClick = async (at: Point) => { await press(at); await press(at, false, 2); };
    // A key as the keyboard sends it: Enter with its text, which activates a focused button.
    const key = async (name: "ArrowDown" | "ArrowUp" | "Enter") => {
      const code = { ArrowDown: 40, ArrowUp: 38, Enter: 13 }[name];
      await command("Input.dispatchKeyEvent", name === "Enter" ? { type: "keyDown", key: name, code: name, windowsVirtualKeyCode: code, text: "\r", unmodifiedText: "\r" }
        : { type: "rawKeyDown", key: name, code: name, windowsVirtualKeyCode: code });
      await command("Input.dispatchKeyEvent", { type: "keyUp", key: name, code: name, windowsVirtualKeyCode: code });
    };
    const opened = () => evaluate<string[]>("checkedFixture.state.opened");
    // Twenty-four sessions: more rows than the table shows, and draws, at once.
    const show = async () => {
      await evaluate("checkedFixture.show(20)");
      assert.equal(await wait(`${dialog} && !!${box("Older session 2")} && ${scroller}.scrollHeight>${scroller}.clientHeight`), true);
      assert.equal(await evaluate(selectedTitle), "Write the tests");
    };
    await show();

    // The box of the sixth row checks its session, and the rows stay where they are, the first one still selected.
    const sixth = await point(box("Older session 2"));
    assert.equal(await under(box("Older session 2"), sixth), true);
    await press(sixth);
    assert.equal(await wait(`${status}==='1 selected'`), true, `Not checked; the table scrolled to ${await scrollTop()}.`);
    assert.equal(await scrollTop(), 0);
    assert.equal(await evaluate(selectedTitle), "Write the tests");

    // Beside the box, in its cell: the same. With Shift, beside a box or on it, the rows from the one checked last.
    const beside = await point(cell("Older session 3"), -13);
    assert.equal(await under(cell("Older session 3"), beside) && !await under(box("Older session 3"), beside), true);
    await press(beside);
    assert.equal(await wait(`${status}==='2 selected'`), true);
    await press(await point(cell("Older session 6"), 13), true);
    assert.equal(await wait(`${status}==='5 selected'`), true);
    await press(await point(box("Older session 8")), true);
    assert.equal(await wait(`${status}==='7 selected'`), true);
    assert.deepEqual(await evaluate(checkedTitles), [2, 3, 4, 5, 6, 7, 8].map(number => `Older session ${number}`));
    assert.equal(await scrollTop(), 0);
    assert.equal(await evaluate(selectedTitle), "Write the tests");

    // A session that cannot be checked is not, from its cell or its box.
    assert.equal(await evaluate(`${box("Older session 10")}.disabled`), true);
    await press(await point(cell("Older session 10"), -13));
    await press(await point(box("Older session 10")));
    assert.equal(await evaluate(`${box("Older session 10")}.checked`), false);
    assert.equal(await evaluate(status), "7 selected");

    // The row cut by the bottom of the table: a press selects or checks it where it is. Checked, its box has the keyboard:
    // the arrows move on from the row, scrolling the next one just into view, and Enter opens nothing.
    const cut = Math.floor(await shown() / rowHeight);
    assert.equal((cut + 1) * rowHeight > await shown() && cut * rowHeight < await shown(), true, "The table shows part of a row at its bottom.");
    // The four newest sessions come first, then the older ones in their order.
    const cutTitle = `Older session ${cut - 3}`, nextTitle = `Older session ${cut - 2}`;
    assert.equal(await evaluate(`${dialog}.querySelector('.bp6-table-cell-row-${cut} .session-browser-name').textContent`), cutTitle);
    await press(await point(title(cutTitle)));
    assert.equal(await wait(`${selectedTitle}===${JSON.stringify(cutTitle)}`), true);
    assert.equal(await scrollTop(), 0, "A row pressed with the mouse stays under the pointer.");
    await press(await point(box(cutTitle)));
    assert.equal(await wait(`${status}==='8 selected'`), true);
    assert.equal(await scrollTop(), 0);
    assert.equal(await evaluate(selectedTitle), cutTitle);
    assert.equal(await evaluate(`document.activeElement===${box(cutTitle)}`), true);
    await key("ArrowDown");
    assert.equal(await wait(`${selectedTitle}===${JSON.stringify(nextTitle)}`), true, "The arrows move from a box checked with the mouse.");
    assert.equal(Math.abs(await scrollTop() - ((cut + 2) * rowHeight - await shown())) <= 1, true, `Scrolled to ${await scrollTop()}: the next row just comes into view.`);
    await key("Enter");
    await evaluate("new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(()=>setTimeout(resolve,100))))");
    assert.equal(await evaluate(`!!${dialog} && ${status}`), "8 selected", "Enter from a box keeps the browser and its checks.");
    assert.deepEqual(await opened(), []);
    // From a row, Enter opens the selected session.
    await press(await point(title(nextTitle)));
    await key("Enter");
    assert.equal(await wait(`!${dialog}`), true);
    assert.deepEqual(await opened(), [`older-${cut - 3}`]);

    // A double-click on the cut row opens its session, not the one scrolled under the pointer after the first click.
    await show();
    await doubleClick(await point(title(cutTitle)));
    assert.equal(await wait(`!${dialog}`), true);
    assert.deepEqual(await opened(), [`older-${cut - 3}`, `older-${cut - 4}`]);

    // From the search box, which has the keyboard when the browser opens, Enter opens the selected session.
    await show();
    assert.equal(await evaluate(`document.activeElement===${dialog}.querySelector('input[type=search]')`), true);
    await key("Enter");
    assert.equal(await wait(`!${dialog}`), true);
    assert.deepEqual(await opened(), [`older-${cut - 3}`, `older-${cut - 4}`, "tests"]);

    // The box of the header checks every session shown that can be, then none.
    await show();
    const every = await point(header('input[aria-label="Select every session shown"]'));
    assert.equal(await under(header('input[aria-label="Select every session shown"]'), every), true, "The box of the header is under the pointer, not the header around it.");
    await press(every);
    assert.equal(await wait(`${status}==='23 selected'`), true);
    await press(every);
    assert.equal(await wait(`!${status}`), true);

    // A sort button of the header sorts, by title the first in the order of the alphabet first, and shows the selected row where
    // the sort put it: the last one. The button keeps the keyboard: the arrows move through the rows, and Enter sorts again.
    const sortByTitle = header('button.session-browser-sort[data-column="title"]');
    await press(await point(title("Write the tests")));
    assert.equal(await wait(`${selectedTitle}==='Write the tests'`), true);
    const byTitle = await point(sortByTitle);
    assert.equal(await under(sortByTitle, byTitle), true, "The sort button is under the pointer.");
    await press(byTitle);
    assert.equal(await wait(`${sortByTitle}.textContent.endsWith('sorted ascending')`), true);
    assert.equal(await wait(`${dialog}.querySelector('.bp6-table-quadrant-main .bp6-table-cell-row-23 .session-browser-name')?.textContent==='Write the tests'`), true,
      "The selected row is drawn where the sort put it.");
    assert.equal(Math.abs(await scrollTop() - (24 * rowHeight - await shown())) <= 1, true, `Scrolled to ${await scrollTop()}: the selected row comes into view.`);
    assert.equal(await evaluate(`document.activeElement===${sortByTitle}`), true);
    await key("ArrowUp");
    assert.equal(await wait(`${selectedTitle}==='Check the lexer'`), true, "The arrows move from a sort button.");
    await key("Enter");
    assert.equal(await wait(`${sortByTitle}.textContent.endsWith('sorted descending')`), true, "Enter on a sort button sorts.");
    assert.equal(await evaluate(`!!${dialog}`), true);
    // Double-clicking a check cell toggles checks without opening a session.
    await show();
    const checkPoint = await point(cell("Older session 2"), -13);
    await doubleClick(checkPoint);
    assert.equal(await evaluate(`!!${dialog}`), true, "Double-clicking a check cell does not open a session.");

    // A data-driven removal of the selected row while scrolled down falls back to row 0 and scrolls it back into view.
    await press(await point(sortByTitle));
    assert.equal(await wait(`${sortByTitle}.textContent.endsWith('sorted ascending') && ${scroller}.scrollTop > 0`), true);
    await evaluate(`checkedFixture.drop('tests')`);
    assert.equal(await wait(`${selectedTitle}==='Older session 1' && ${scroller}.scrollTop===0`), true, "Removing the selected row while scrolled down reveals the fallback row.");
    assert.deepEqual(await opened(), [`older-${cut - 3}`, `older-${cut - 4}`, "tests"]);
  } finally {
    await close();
  }
});
