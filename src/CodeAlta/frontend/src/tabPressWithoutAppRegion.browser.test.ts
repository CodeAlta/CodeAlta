import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "./browserTarget";
import { withSessionWindow, type SessionWindow } from "./sessionWindowHarness";
import { testLimit } from "./testTime";

// The window itself (main.tsx) over an isolated host, in a web view without the CSS `app-region` (WebKitGTK): the
// desktop shell then moves the window on the mouse press of a title-bar drag region and cancels that press, and the
// compositor keeps the release. A press on the close button of a tab, or on the tab in front, must not reach it, or
// the tab is never closed nor shown; nor must a press in the gaps of the tabs, which the window leaves to the bar
// where the view has `app-region`.

// What the shell does where the view has no `app-region`: a mouse press in a drag region, outside what is
// exempted from it, starts the move of the window and is cancelled. It counts them, and cancels the press.
// The compositor keeps the release of that press: the page never sees it, and the web view takes the button as still
// held (`pressHeld`). It then reports the next press as a move of a pointer already pressed, with no pointer press but
// with its mouse press, until the release of that press.
const shellWithoutAppRegion = `(() => {
  CSS.supports = () => false;
  window.windowMoves = 0; window.pressHeld = false;
  let keptRelease = false;
  document.addEventListener("mousedown", event => {
    const target = event.target;
    if (event.button !== 0 || !(target instanceof Element) || !target.closest("[data-neoastra-drag-region]")) return;
    if (target.closest("a,button,input,select,textarea,summary,label,[role=button],[contenteditable],[data-neoastra-no-drag]")) return;
    event.preventDefault(); window.windowMoves++; window.pressHeld = keptRelease = true;
  });
  window.addEventListener("pointerdown", event => {
    keptRelease = false;
    if (!window.pressHeld) return;
    event.stopImmediatePropagation();
    event.target.dispatchEvent(new PointerEvent("pointermove", { bubbles: true, cancelable: true, composed: true, pointerId: event.pointerId,
      pointerType: event.pointerType, isPrimary: event.isPrimary, button: -1, buttons: 1, clientX: event.clientX, clientY: event.clientY }));
  }, true);
  window.addEventListener("pointerup", event => { if (keptRelease) event.stopImmediatePropagation(); else window.pressHeld = false; }, true);
  for (const type of ["mouseup", "click"]) window.addEventListener(type, event => { if (keptRelease) event.stopImmediatePropagation(); }, true);
})()`;

/** The pointer pressed and released at a point of the page, where no element is to be aimed at. */
async function pressAt(command: SessionWindow["command"], { x, y }: Readonly<{ x: number; y: number }>) {
  await command("Input.dispatchMouseEvent", { type: "mouseMoved", x, y });
  await command("Input.dispatchMouseEvent", { type: "mousePressed", x, y, button: "left", clickCount: 1 });
  await command("Input.dispatchMouseEvent", { type: "mouseReleased", x, y, button: "left", clickCount: 1 });
}

test("a press on a tab of the title bar is not a press of the window's drag region", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true" }, async ({ command, evaluate, until, shown, press, session, title, exceptions }) => {
    await until(`!!${session("two")} && ${session("one")}.getAttribute('aria-pressed')==='true'`, "the selected project with session one open");
    await press(session("two"), 2);
    await shown(["one - Project", "two - Project*"], "two tabs, the second in front");
    assert.equal(await evaluate(`document.querySelector('.session-dock .flexlayout__tab_button').closest('[data-neoastra-drag-region]') !== null`), true, "the tabs are in a drag region");

    await evaluate(shellWithoutAppRegion);
    const closeButton = (text: string) => `${title(text)}.closest('.flexlayout__tab_button').querySelector('.flexlayout__tab_button_trailing')`;

    // The tab in front is pressed: it has nothing to select, and its press is not the window's.
    await press(title("two - Project"));
    await shown(["one - Project", "two - Project*"], "the tab in front, still in front");
    assert.equal(await evaluate(`window.windowMoves`), 0, "a press on the tab in front does not move the window");
    // The tab behind is shown by its press.
    await press(title("one - Project"));
    await shown(["one - Project*", "two - Project"], "the first tab in front");
    assert.equal(await evaluate(`window.windowMoves`), 0, "a press on a tab behind does not move the window");
    // The gaps of the tabs are the bar's too, as where the view has `app-region`: a press that misses a tab by a
    // pixel, between two tabs or beside the first one, shows no other tab and does not move the window.
    await press(`document.querySelector('.session-dock [data-neoastra-drag-region] .flexlayout__tabset_tab_divider')`);
    assert.equal(await evaluate(`window.windowMoves`), 0, "a press between two tabs does not move the window");
    const beside = await evaluate(`(() => {
      const tab = document.querySelector('.session-dock [data-neoastra-drag-region] .flexlayout__tab_button').getBoundingClientRect();
      const x = tab.left - 3, y = tab.top + tab.height / 2, under = document.elementFromPoint(x, y);
      return { x, y, gap: !!under?.closest('.flexlayout__tabset_tabbar_inner') && !under.closest('.flexlayout__tab_button') };
    })()`) as { x: number; y: number; gap: boolean };
    assert.equal(beside.gap, true, "the point beside the first tab is in the tab bar, on no tab");
    await pressAt(command, beside);
    assert.equal(await evaluate(`window.windowMoves`), 0, "a press beside the first tab does not move the window");
    // So is the space around the buttons that end the bar, while a press on one of them still opens its menu.
    const around = await evaluate(`(() => {
      const toolbar = document.querySelector('.session-dock [data-neoastra-drag-region] .flexlayout__tab_toolbar'), box = toolbar.getBoundingClientRect();
      const x = box.left + 2, y = box.top + box.height / 2;
      return { x, y, toolbar: document.elementFromPoint(x, y) === toolbar };
    })()`) as { x: number; y: number; toolbar: boolean };
    assert.equal(around.toolbar, true, "the point beside the buttons of the bar is on no button");
    await pressAt(command, around);
    assert.equal(await evaluate(`window.windowMoves`), 0, "a press beside the buttons of the bar does not move the window");
    await press(`document.querySelector('.session-dock [data-neoastra-drag-region] .session-tab-more')`);
    await until(`!!document.querySelector('.session-tab-popup')`, "the menu of the pane, opened by its button");
    assert.equal(await evaluate(`window.windowMoves`), 0, "a press on a button of the bar does not move the window");
    await command("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    await until(`!document.querySelector('.session-tab-popup')`, "the menu of the pane closed");
    await shown(["one - Project*", "two - Project"], "the same tab in front after the presses in the gaps");
    // The close button of the tab in front closes it, and the one behind comes to the front.
    await press(closeButton("one - Project"));
    await shown(["two - Project*"], "the tab in front closed by its button");
    assert.equal(await evaluate(`window.windowMoves`), 0, "a press on a close button does not move the window");

    // The empty space of the bar is still the window's: the same press there reaches the shell.
    const empty = await evaluate(`(() => {
      const bar = document.querySelector('.session-dock [data-neoastra-drag-region]'), tab = bar.querySelector('.flexlayout__tab_button').getBoundingClientRect(), box = bar.getBoundingClientRect();
      const x = Math.min(box.right - 4, tab.right + 200), y = tab.top + tab.height / 2;
      return { x, y, bar: document.elementFromPoint(x, y) === bar };
    })()`) as { x: number; y: number; bar: boolean };
    assert.equal(empty.bar, true, "the point past the tabs is on the bar itself");
    await pressAt(command, empty);
    assert.equal(await evaluate(`window.windowMoves`), 1, "a press on the empty space of the bar moves the window");
    assert.deepEqual(exceptions, []);
  });
});

// Once the window was moved from the application mark, the web view takes the button as still held: the press of a tab
// comes with no pointer press, and must not move the window either, or the tabs stay out of reach until a press
// elsewhere in the window.
test("a press on a tab after a move of the window from the title bar is not a press of the window's drag region", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true" }, async ({ command, evaluate, until, shown, press, session, title, exceptions }) => {
    await until(`!!${session("two")} && ${session("one")}.getAttribute('aria-pressed')==='true'`, "the selected project with session one open");
    await press(session("two"), 2);
    await shown(["one - Project", "two - Project*"], "two tabs, the second in front");
    await evaluate(shellWithoutAppRegion);
    const mark = await evaluate(`(() => { const box = document.querySelector('.window-brand-mark').getBoundingClientRect(); return { x: box.left + box.width / 2, y: box.top + box.height / 2 }; })()`) as { x: number; y: number };
    const moveWindow = async (moves: number) => {
      await pressAt(command, mark);
      assert.equal(await evaluate(`window.windowMoves`), moves, "a press on the application mark moves the window");
      assert.equal(await evaluate(`window.pressHeld`), true, "the web view takes the button as still held");
    };

    // The tab behind is shown by its press.
    await moveWindow(1);
    await press(title("one - Project"));
    await shown(["one - Project*", "two - Project"], "the first tab in front");
    assert.equal(await evaluate(`window.windowMoves`), 1, "a press on a tab does not move the window");
    assert.equal(await evaluate(`window.pressHeld`), false, "the release of the press on the tab reached the page");
    // The close button of a tab closes it.
    await moveWindow(2);
    await press(`${title("one - Project")}.closest('.flexlayout__tab_button').querySelector('.flexlayout__tab_button_trailing')`);
    await shown(["two - Project*"], "the tab in front closed by its button");
    assert.equal(await evaluate(`window.windowMoves`), 2, "a press on a close button does not move the window");
    assert.deepEqual(exceptions, []);
  });
});

// The navigation of the title bar is in the drag region of the application mark: its buttons are exempted as every
// button is, and so are the gaps between them.
test("a press between the buttons of the title bar's navigation is not a press of the window's drag region", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true" }, async ({ command, evaluate, until, exceptions }) => {
    const buttons = `[...document.querySelectorAll('.window-brand[data-neoastra-drag-region] .activity-rail button')].filter(button => button.getBoundingClientRect().width > 0)`;
    await until(`${buttons}.length > 1`, "the navigation of the title bar");
    await evaluate(shellWithoutAppRegion);
    const gap = await evaluate(`(() => {
      const [first, second] = ${buttons}.map(button => button.getBoundingClientRect());
      const x = (first.right + second.left) / 2, y = first.top + first.height / 2, under = document.elementFromPoint(x, y);
      return { x, y, between: second.left - first.right, rail: !!under?.closest('.activity-rail') && !under.closest('button') };
    })()`) as { x: number; y: number; between: number; rail: boolean };
    assert.ok(gap.between > 0 && gap.rail, `the point between two buttons of the navigation is on no button: ${JSON.stringify(gap)}`);
    await pressAt(command, gap);
    assert.equal(await evaluate(`window.windowMoves`), 0, "a press between two buttons of the navigation does not move the window");

    // The application mark beside them is still the window's.
    const mark = await evaluate(`(() => { const box = document.querySelector('.window-brand-mark').getBoundingClientRect(); return { x: box.left + box.width / 2, y: box.top + box.height / 2 }; })()`) as { x: number; y: number };
    await pressAt(command, mark);
    assert.equal(await evaluate(`window.windowMoves`), 1, "a press on the application mark moves the window");
    assert.deepEqual(exceptions, []);
  });
});
