import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "./browserTarget";
import { withSessionWindow } from "./sessionWindowHarness";
import { testLimit } from "./testTime";

// The window itself (main.tsx) over an isolated host whose projects are git repositories: the key of the View Changes
// command presses the changes of the Workspace chip above a prompt, the one of the pane the keyboard is in when several
// are shown, and does nothing where there are no changes to show. Each press of a chip is recorded with the tab of its pane.
test("Ctrl+Shift+G opens the changes of the session in front, as its Workspace chip does", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true", settingsFixtureSecondProject: "true" }, async ({ command, evaluate, until, shown, press, session, scope, title, tabs, exceptions }) => {
    const frames = `new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true)))))`;
    const chip = `document.querySelector('.session-workspace[data-active="true"] button.workspace-chip-changes')`;
    const changesKey = async () => {
      // Ctrl and Shift held, then G: modifiers 2 (Ctrl) + 8 (Shift).
      await command("Input.dispatchKeyEvent", { type: "rawKeyDown", key: "G", code: "KeyG", windowsVirtualKeyCode: 71, modifiers: 10 });
      await command("Input.dispatchKeyEvent", { type: "keyUp", key: "G", code: "KeyG", windowsVirtualKeyCode: 71, modifiers: 10 });
    };
    const inPrompt = `!!document.activeElement?.closest('#session-prompt')`;
    const presses = () => evaluate(`window.chipPresses`) as Promise<string[]>;
    const pressed = (expected: string[], what: string) => until(`JSON.stringify(window.chipPresses) === ${JSON.stringify(JSON.stringify(expected))}`, what);
    const closeChanges = async (name: string) => {
      await press(`${title(name)}.closest('.flexlayout__tab_button').querySelector('.flexlayout__tab_button_trailing')`);
      await until(`!${title(name)}`, `${name} closed`);
    };
    const choose = async (text: string) => {
      const entry = `[...document.querySelectorAll('.session-tab-popup [role="menuitem"]')].find(item => item.textContent.trim() === ${JSON.stringify(text)})`;
      await until(`!!${entry}`, `the entry ${text}`);
      await press(entry);
      await until(`!document.querySelector('.session-tab-popup')`, `the menu closed after ${text}`);
    };

    await until(`!!${session("two")} && ${session("one")}.getAttribute('aria-pressed')==='true'`, "the selected project with session one open");
    await press(session("one"), 2);
    await until(`!!${chip} && ${inPrompt}`, "session one kept, its prompt with the keyboard, the changes on its Workspace chip");
    // The chip names the key where it names what a press does.
    assert.equal(await evaluate(`${chip}.title`), "View changes (Ctrl+Shift+G)\n2 changed file(s) against HEAD");
    await shown(["one - Project*"], "the session alone in the dock");
    await evaluate(`(() => { window.chipPresses = []; document.addEventListener('click', event => {
      const pressed = event.target instanceof Element ? event.target.closest('button.workspace-chip-changes') : null;
      if (pressed) window.chipPresses.push(document.getElementById(pressed.closest('.flexlayout__tab')?.getAttribute('aria-labelledby') ?? '')?.querySelector('[data-session-node]')?.textContent.trim() ?? '?');
    }, true); })()`);

    // From the prompt, where the key is no typing: the Changes tab of the project opens beside the session, and nothing is typed.
    await changesKey();
    await shown(["one - Project*", "Changes Project*"], "the Changes tab of the project, in a pane beside the session");
    await pressed(["one - Project"], "one press, on the chip of the session");
    assert.equal(await evaluate(`document.querySelector('#session-prompt .view-lines')?.textContent.replaceAll('\\u00a0', ' ').trim() ?? ''`), "");

    // With the keyboard in the Changes tab, which is no session, the key presses nothing.
    await press(title("Changes Project"));
    await until(`!document.activeElement?.closest('.session-workspace')`, "the keyboard out of the session");
    await changesKey();
    await evaluate(frames);
    assert.deepEqual(await presses(), ["one - Project"]);
    await closeChanges("Changes Project");
    await shown(["one - Project*"], "the session alone again");

    // Outside a text as well: with the keyboard nowhere, the key is for the session in front.
    await until(`!!${chip}`, "the Workspace chip of the session in front again");
    await evaluate(`document.activeElement?.blur()`);
    await changesKey();
    await pressed(["one - Project", "one - Project"], "a second press, from outside a text");
    await closeChanges("Changes Project");

    // Two sessions side by side: the key is for the one whose pane has the keyboard.
    await press(session("two"), 2);
    await press(title("two - Project"), 1, "right");
    await choose("Split right");
    await until(`document.querySelectorAll('.session-dock .flexlayout__tabset').length === 2`, "two panes");
    await press(title("one - Project"));
    await until(`${session("one")}.getAttribute('aria-pressed')==='true' && ${inPrompt}`, "the keyboard in the prompt of session one");
    await changesKey();
    await pressed(["one - Project", "one - Project", "one - Project"], "the chip of the pane of session one");
    await press(title("two - Project"));
    await until(`${session("two")}.getAttribute('aria-pressed')==='true' && ${inPrompt}`, "the keyboard in the prompt of session two");
    await changesKey();
    await pressed(["one - Project", "one - Project", "one - Project", "two - Project"], "the chip of the pane of session two");
    await closeChanges("Changes Project");

    // The prompt of a new session has the changes of its project. Beside them, the keyboard goes back to that prompt
    // without a click, as the Tab key takes it: the key is for the prompt it is in, though the tab shown is the changes.
    await press(scope("other"));
    const draft = `document.querySelector('.session-workspace.blank-project button.workspace-chip-changes')`;
    await until(`!!${title("New session — Other project")} && !!${draft}`, "the prompt of a new session of the other project, with its changes");
    await changesKey();
    await until(`!!${title("Changes Other project")}`, "the changes of the other project");
    assert.equal((await presses()).at(-1), "New session — Other project");
    await press(title("Changes Other project"));
    await until(`!document.activeElement?.closest('.session-workspace')`, "the keyboard in the changes");
    const count = (await presses()).length;
    await evaluate(`${draft}.focus()`);
    await changesKey();
    await until(`window.chipPresses.length === ${count + 1}`, "a press from the prompt of the new session, beside its changes");
    assert.equal((await presses()).at(-1), "New session — Other project");
    await closeChanges("Changes Other project");

    // A chat works in no project: its prompt has no Workspace chip, and the key opens nothing.
    await press(`document.querySelector('.project-action-row > button[data-scope=""] .tree-twist')`);
    await until(`!!${session("chat-1")}`, "the chats, opened by their chevron");
    await press(session("chat-1"), 2);
    await until(`!!${title("chat-1 - Chat")} && !!document.activeElement?.closest('.session-workspace') && !document.activeElement.closest('.session-workspace').querySelector('button.workspace-chip-changes')`,
      "the prompt of the chat with the keyboard, without changes");
    const before = await evaluate(tabs), pressesBefore = await presses();
    await changesKey();
    await evaluate(frames);
    assert.deepEqual(await evaluate(tabs), before);
    assert.deepEqual(await presses(), pressesBefore);
    assert.equal(await evaluate(`!!document.querySelector('.bp6-toast')`), false, "nothing is said either");
    assert.deepEqual(exceptions, []);
  }, new URL("./viewChangesKey.neoastra.mount.ts", import.meta.url));
});
