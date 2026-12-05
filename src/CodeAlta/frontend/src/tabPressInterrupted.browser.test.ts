import assert from "node:assert/strict";
import test from "node:test";
import { steadyPoint } from "./browserPointer";
import { browserExecutable } from "./browserTarget";
import { withSessionWindow, type SessionWindow } from "./sessionWindowHarness";
import { testLimit } from "./testTime";

// The window itself (main.tsx) over an isolated host. The dock holds the press of a tab until its release, to tell a
// click from a drag, and stops holding it when what it was pressed with is no longer true. A press that had not
// become a drag is still a click of its tab at its release; a drag, a press that left its tab and a press the Escape
// key ended are not.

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

const running = `[{ sessionId: "two", projectId: "project", title: "two", running: true, backgroundTasks: 0, failed: false, waiting: false, ancestors: [] }]`;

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
    await evaluate(`(sessionListFixture.titles = { two: "two again" }, spacesFixture.sessions = ${running}, spacesFixture.tell({ kind: "activity" }), true)`);
    await until(`!!${title("two again - Project")}`, "the list of sessions read again while the tab is pressed");
    assert.deepEqual(await evaluate(tabs), ["one - Project", "two again - Project*"], "the press alone shows no tab");
    await mouse.up(one);
    await shown(["one - Project*", "two again - Project"], "the pressed tab in front at its release");
    assert.deepEqual(exceptions, []);
  }, new URL("./sessionListRefresh.neoastra.mount.ts", import.meta.url));
});

test("a tab released after the list of sessions was read again and before the window is drawn with it is shown", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true" }, async window => {
    const { evaluate, until, shown, press, session, title, exceptions } = window, mouse = pointer(window);
    await until(`!!${session("two")} && ${session("one")}.getAttribute('aria-pressed')==='true'`, "the selected project with session one open");
    await press(session("one"), 2);
    await press(session("two"), 2);
    await shown(["one - Project", "two - Project*"], "two tabs, the second in front");

    // The list of sessions is being read when the tab behind is pressed. Its answer comes at the end of a moment in
    // which the page is busy, and the release during that moment: the page gets the release right after the answer,
    // when it knows the new list and is not drawn with it yet. The release is sent while the page is busy, so before
    // the page says that it answered.
    await evaluate(`(sessionListFixture.hold = true, sessionListFixture.titles = { two: "two again" }, spacesFixture.sessions = ${running}, spacesFixture.tell({ kind: "activity" }), true)`);
    await until(`!!sessionListFixture.waiting`, "the list of sessions being read");
    const one = await mouse.at(title("one - Project"));
    await mouse.down(one);
    const answered = evaluate(`(sessionListFixture.hold = false, sessionListFixture.answerAfterBusy(600), true)`);
    await mouse.up(one);
    await answered;
    await shown(["one - Project*", "two again - Project"], "the pressed tab in front, in the window drawn with the new list");
    // That late click is a click like any other: the prompt of its session has the keyboard.
    await until(`!!document.activeElement?.closest('#session-prompt')`, "the prompt with the keyboard after the late click");
    assert.deepEqual(exceptions, []);
  }, new URL("./sessionListRefresh.neoastra.mount.ts", import.meta.url));
});

test("a tab press that the dock stopped holding is a click only when it never became a drag and stayed on its tab", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true" }, async window => {
    const { command, evaluate, until, shown, press, session, title, tabs, exceptions } = window, mouse = pointer(window);
    await until(`!!${session("two")} && ${session("one")}.getAttribute('aria-pressed')==='true'`, "the selected project with session one open");
    await press(session("one"), 2);
    await press(session("two"), 2);
    // A third tab, in front: a press of the first tab released on the second one must leave it there.
    await evaluate(`document.querySelector('#project-list button[title="Open the code editor"]').click()`);
    await shown(["one - Project", "two - Project", "Editor Project*"], "three tabs, the editor in front");
    const one = await mouse.at(title("one - Project")), two = await mouse.at(title("two - Project")), editor = await mouse.at(title("Editor Project"));
    const mark = await mouse.at(`document.querySelector('.window-brand-mark')`);
    const beside = (point: Readonly<{ x: number; y: number }>, by: number) => ({ x: point.x + by, y: point.y });
    const escape = async () => {
      await command("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
      await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    };
    const unchanged = async (expected: string[], what: string) => { await mouse.settle(); assert.deepEqual(await evaluate(tabs), expected, what); };

    // The web view reports a move of the pointer with no button during the press, as WebKitGTK does when the
    // pointer enters or leaves it: the release on the tab still shows it.
    await mouse.down(one);
    await mouse.move(beside(one, 1), false);
    await mouse.up(beside(one, 1));
    await shown(["one - Project*", "two - Project", "Editor Project"], "the tab pressed through a move with no button, in front");
    const first = ["one - Project*", "two - Project", "Editor Project"];

    // The same press, released on another tab: it left its tab, and shows neither that tab nor its own.
    await mouse.down(two);
    await mouse.move(beside(two, 1), false);
    await mouse.move(editor, false);
    await mouse.up(editor);
    await unchanged(first, "a press released on another tab shows no tab");

    // A drag that was given up is no click: the tab is neither moved nor shown.
    await mouse.down(two);
    await mouse.move(beside(two, 12), true);
    await until(`document.querySelector('.session-tabs').dataset.dragging === 'true'`, "the tab being dragged");
    await mouse.move(beside(two, 13), false);
    await mouse.up(beside(two, 13));
    await unchanged(first, "a drag that was given up shows no tab");

    // Nor is a drag that starts once the dock stopped holding the press, released on the same tab.
    await mouse.down(two);
    await mouse.move(beside(two, 1), false);
    await mouse.move(beside(two, 20), true);
    await mouse.up(beside(two, 20));
    await unchanged(first, "a drag started after the dock stopped holding the press shows no tab");

    // Nor is a press that was already as far as a drag when the dock stopped holding it, and came back to be released.
    await mouse.down(two);
    await mouse.move(beside(two, 20), false);
    await mouse.move(beside(two, 1), false);
    await mouse.up(beside(two, 1));
    await unchanged(first, "a press that went away before the dock stopped holding it shows no tab");

    // Nor is one that went away outside the dock once the dock had stopped holding it.
    await mouse.down(two);
    await mouse.move(beside(two, 1), false);
    await mouse.move(mark, false);
    await mouse.move(beside(two, 1), false);
    await mouse.up(beside(two, 1));
    await unchanged(first, "a press that went out of the dock and came back shows no tab");

    // Nor is a press that the Escape key ended, while the dock held it or after.
    await mouse.down(two);
    await escape();
    await mouse.up(two);
    await unchanged(first, "a press ended by the Escape key shows no tab");
    await mouse.down(two);
    await mouse.move(beside(two, 1), false);
    assert.equal(await evaluate(`(document.querySelector('.window-brand .activity-rail button').focus(), !document.activeElement.closest('.session-tabs'))`), true, "the keyboard outside the dock");
    await escape();
    await mouse.up(beside(two, 1));
    await unchanged(first, "a press the dock stopped holding, then ended by the Escape key, shows no tab");

    // Nor is a press whose main button is released while another button of the pointer is held: the page gets that
    // release as a move, and the release of the other button is not the release of the press.
    await mouse.down(editor);
    await command("Input.dispatchMouseEvent", { type: "mousePressed", x: editor.x, y: editor.y, button: "right", buttons: 3, clickCount: 1 });
    await command("Input.dispatchMouseEvent", { type: "mouseReleased", x: editor.x, y: editor.y, button: "left", buttons: 2, clickCount: 1 });
    await command("Input.dispatchMouseEvent", { type: "mouseReleased", x: editor.x, y: editor.y, button: "right", buttons: 0, clickCount: 1 });
    await unchanged(first, "a press released while another button is held shows no tab");
    await escape();

    // The window lost the keyboard for a moment during the press: the release on the tab still shows it.
    await mouse.down(two);
    await evaluate(`(window.dispatchEvent(new Event("blur")), true)`);
    await mouse.up(two);
    await shown(["one - Project", "two - Project*", "Editor Project"], "the tab pressed while the window lost the keyboard, in front");
    const second = ["one - Project", "two - Project*", "Editor Project"];

    // A press the dock stopped holding, released outside the dock, leaves nothing behind: a later press that starts
    // elsewhere in the window and is released on that tab is no click of it.
    await mouse.down(one);
    await mouse.move(beside(one, 1), false);
    await mouse.move(mark, false);
    await mouse.up(mark);
    await mouse.down(mark);
    await mouse.move(one, true);
    await mouse.up(one);
    await unchanged(second, "a press started elsewhere and released on a tab shows no tab");

    // Nothing is left of those presses: the next one is a press like any other.
    await press(title("one - Project"));
    await shown(first, "the first tab in front again");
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