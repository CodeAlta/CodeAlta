import assert from "node:assert/strict";
import test from "node:test";
import { steadyPoint } from "./browserPointer";
import { browserExecutable } from "./browserTarget";
import { withSessionWindow, type SessionWindow } from "./sessionWindowHarness";
import { testLimit } from "./testTime";

// The window itself (main.tsx) over an isolated host. The dock holds the press of a tab until its release, to tell a
// click from a drag, and stops holding it when what it was pressed with is no longer true. A press that had not
// become a drag is still a click of its tab at its release; a drag that was given up, a press that left its tab and
// a press the Escape key ended are not.

/** The pointer of a test that presses, moves and releases in steps of its own. */
function pointer({ command, evaluate }: Pick<SessionWindow, "command" | "evaluate">) {
  return {
    /** The middle of an element (a page expression), once it holds still. */
    async at(element: string): Promise<{ x: number; y: number }> {
      const reply = await command("Runtime.evaluate", { expression: steadyPoint(element, "nearest"), returnByValue: true, awaitPromise: true });
      const value = reply.result?.value as { x: number; y: number } | { problem: string } | undefined;
      assert.ok(value && !("problem" in value), `no point for ${element}: ${value && "problem" in value ? value.problem : "no answer"}`);
      return value;
    },
    async down({ x, y }: Readonly<{ x: number; y: number }>) {
      await command("Input.dispatchMouseEvent", { type: "mouseMoved", x, y });
      await command("Input.dispatchMouseEvent", { type: "mousePressed", x, y, button: "left", buttons: 1, clickCount: 1 });
    },
    /** A move of the pointer, with the main button held or, as some web views report it during a press, with none. */
    move: ({ x, y }: Readonly<{ x: number; y: number }>, held: boolean) =>
      command("Input.dispatchMouseEvent", { type: "mouseMoved", x, y, button: held ? "left" : "none", buttons: held ? 1 : 0 }),
    up: ({ x, y }: Readonly<{ x: number; y: number }>) =>
      command("Input.dispatchMouseEvent", { type: "mouseReleased", x, y, button: "left", buttons: 0, clickCount: 1 }),
    /** The page had the time to answer what was done: a few frames and the timers they start. */
    settle: () => evaluate(`new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => setTimeout(() => resolve(true), 150))))`),
  };
}

test("a tab pressed while the list of sessions is read again is shown at its release", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true" }, async window => {
    const { evaluate, until, shown, press, session, title, tabs, exceptions } = window, mouse = pointer(window);
    await until(`!!${session("two")} && ${session("one")}.getAttribute('aria-pressed')==='true'`, "the selected project with session one open");
    await press(session("one"), 2);
    await press(session("two"), 2);
    await shown(["one - Project", "two - Project*"], "two tabs, the second in front");

    // The tab behind is pressed. Before its release the host says that a session runs: the window reads its list of
    // sessions again, where the other session has a new title, and is drawn with it.
    const one = await mouse.at(title("one - Project"));
    await mouse.down(one);
    await evaluate(`(sessionListFixture.titles = { two: "two again" },
      spacesFixture.sessions = [{ sessionId: "two", projectId: "project", title: "two", running: true, backgroundTasks: 0, failed: false, waiting: false, ancestors: [] }],
      spacesFixture.tell({ kind: "activity" }), true)`);
    await until(`!!${title("two again - Project")}`, "the list of sessions read again while the tab is pressed");
    assert.deepEqual(await evaluate(tabs), ["one - Project", "two again - Project*"], "the press alone shows no tab");
    await mouse.up(one);
    await shown(["one - Project*", "two again - Project"], "the pressed tab in front at its release");
    assert.deepEqual(exceptions, []);
  }, new URL("./sessionListRefresh.neoastra.mount.ts", import.meta.url));
});

test("a tab press that the dock stopped holding is a click only when it never became a drag and stayed on its tab", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true" }, async window => {
    const { command, evaluate, until, shown, press, session, title, tabs, exceptions } = window, mouse = pointer(window);
    await until(`!!${session("two")} && ${session("one")}.getAttribute('aria-pressed')==='true'`, "the selected project with session one open");
    await press(session("one"), 2);
    await press(session("two"), 2);
    await shown(["one - Project", "two - Project*"], "two tabs, the second in front");
    const one = await mouse.at(title("one - Project")), two = await mouse.at(title("two - Project"));
    const beside = (point: Readonly<{ x: number; y: number }>, by: number) => ({ x: point.x + by, y: point.y });

    // The web view reports a move of the pointer with no button during the press, as WebKitGTK does when the
    // pointer enters or leaves it: the release on the tab still shows it.
    await mouse.down(one);
    await mouse.move(beside(one, 1), false);
    await mouse.up(beside(one, 1));
    await shown(["one - Project*", "two - Project"], "the tab pressed through a move with no button, in front");

    // The same press, released on another tab: it left its tab, and shows neither.
    await mouse.down(two);
    await mouse.move(beside(two, 1), false);
    await mouse.move(one, false);
    await mouse.up(one);
    await mouse.settle();
    assert.deepEqual(await evaluate(tabs), ["one - Project*", "two - Project"], "a press released on another tab shows no tab");

    // A drag that was given up is no click: the tab is neither moved nor shown.
    await mouse.down(two);
    await mouse.move(beside(two, 12), true);
    await until(`document.querySelector('.session-tabs').dataset.dragging === 'true'`, "the tab being dragged");
    await mouse.move(beside(two, 13), false);
    await mouse.up(beside(two, 13));
    await mouse.settle();
    assert.deepEqual(await evaluate(tabs), ["one - Project*", "two - Project"], "a drag that was given up shows no tab");

    // Nor is a press that the Escape key ended.
    await mouse.down(two);
    await command("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    await mouse.up(two);
    await mouse.settle();
    assert.deepEqual(await evaluate(tabs), ["one - Project*", "two - Project"], "a press ended by the Escape key shows no tab");

    // The window lost the keyboard for a moment during the press: the release on the tab still shows it.
    await mouse.down(two);
    await evaluate(`(window.dispatchEvent(new Event("blur")), true)`);
    await mouse.up(two);
    await shown(["one - Project", "two - Project*"], "the tab pressed while the window lost the keyboard, in front");

    // A press the dock stopped holding, released outside the dock, leaves nothing behind: a later press that starts
    // elsewhere in the window and is released on that tab is no click of it.
    const mark = await mouse.at(`document.querySelector('.window-brand-mark')`);
    await mouse.down(one);
    await mouse.move(beside(one, 1), false);
    await mouse.move(mark, false);
    await mouse.up(mark);
    await mouse.down(mark);
    await mouse.move(one, true);
    await mouse.up(one);
    await mouse.settle();
    assert.deepEqual(await evaluate(tabs), ["one - Project", "two - Project*"], "a press started elsewhere and released on a tab shows no tab");

    // Nothing is left of those presses: the next one is a press like any other.
    await press(title("one - Project"));
    await shown(["one - Project*", "two - Project"], "the first tab in front again");
    assert.deepEqual(exceptions, []);
  });
});

test("a tab is still moved by a drag and closed by the middle button", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true" }, async window => {
    const { command, until, shown, press, session, title, exceptions } = window, mouse = pointer(window);
    await until(`!!${session("two")} && ${session("one")}.getAttribute('aria-pressed')==='true'`, "the selected project with session one open");
    await press(session("one"), 2);
    await press(session("two"), 2);
    await shown(["one - Project", "two - Project*"], "two tabs, the second in front");

    // The first tab is dragged past the middle of the second one: it goes after it, and comes to the front.
    const one = await mouse.at(title("one - Project")), two = await mouse.at(title("two - Project"));
    const past = { x: two.x + 30, y: two.y };
    await mouse.down(one);
    await mouse.move({ x: one.x + 8, y: one.y }, true);
    await mouse.move(past, true);
    await until(`document.querySelector('.session-tabs').dataset.dragging === 'true'`, "the tab being dragged");
    await mouse.up(past);
    await shown(["two - Project", "one - Project*"], "the dragged tab after the other one, in front");

    // The middle button closes the tab it is pressed on, behind the one in front.
    const behind = await mouse.at(title("two - Project"));
    await command("Input.dispatchMouseEvent", { type: "mouseMoved", x: behind.x, y: behind.y });
    await command("Input.dispatchMouseEvent", { type: "mousePressed", x: behind.x, y: behind.y, button: "middle", buttons: 4, clickCount: 1 });
    await command("Input.dispatchMouseEvent", { type: "mouseReleased", x: behind.x, y: behind.y, button: "middle", buttons: 0, clickCount: 1 });
    await shown(["one - Project*"], "the tab closed by the middle button");
    assert.deepEqual(exceptions, []);
  });
});
