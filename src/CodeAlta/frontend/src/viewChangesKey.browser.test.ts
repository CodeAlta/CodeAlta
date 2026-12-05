import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "./browserTarget";
import { withSessionWindow } from "./sessionWindowHarness";
import { testLimit } from "./testTime";

// The window itself (main.tsx) over an isolated host whose projects are git repositories: the key of the View Changes
// command opens what a press on the changes of the Workspace chip above the prompt opens, and does nothing where the
// prompt in front has no changes to show.
test("Ctrl+Shift+G opens the changes of the session in front, as its Workspace chip does", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true" }, async ({ command, evaluate, until, shown, press, session, title, tabs, exceptions }) => {
    const frames = `new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true)))))`;
    const chip = `document.querySelector('.session-workspace[data-active="true"] button.workspace-chip-changes')`;
    const changesKey = async () => {
      // Ctrl and Shift held, then G: modifiers 2 (Ctrl) + 8 (Shift).
      await command("Input.dispatchKeyEvent", { type: "rawKeyDown", key: "G", code: "KeyG", windowsVirtualKeyCode: 71, modifiers: 10 });
      await command("Input.dispatchKeyEvent", { type: "keyUp", key: "G", code: "KeyG", windowsVirtualKeyCode: 71, modifiers: 10 });
    };
    const inPrompt = `!!document.activeElement?.closest('#session-prompt')`;

    await until(`!!${session("two")} && ${session("one")}.getAttribute('aria-pressed')==='true'`, "the selected project with session one open");
    await press(session("one"), 2);
    await until(`!!${chip} && ${inPrompt}`, "session one kept, its prompt with the keyboard, the changes on its Workspace chip");
    // The chip names the key where it names what a press does.
    assert.equal(await evaluate(`${chip}.title`), "View changes (Ctrl+Shift+G)\n2 changed file(s) against HEAD");
    await shown(["one - Project*"], "the session alone in the dock");

    // From the prompt, where the key is no typing: the Changes tab of the project opens, and nothing is typed.
    await changesKey();
    await shown(["one - Project*", "Changes Project*"], "the Changes tab of the project, in a pane beside the session");
    assert.equal(await evaluate(`document.querySelector('#session-prompt .view-lines')?.textContent.replaceAll('\\u00a0', ' ').trim() ?? ''`), "");

    // The Changes tab is the one shown now, not a session: the key does nothing more.
    await changesKey();
    await evaluate(frames);
    await shown(["one - Project*", "Changes Project*"], "the same tabs");

    // Back on the session, with the Changes tab closed: the key opens it again, from outside a text as well.
    await press(`${title("Changes Project")}.closest('.flexlayout__tab_button').querySelector('.flexlayout__tab_button_trailing')`);
    await shown(["one - Project*"], "the Changes tab closed");
    await until(`!!${chip}`, "the Workspace chip of the session in front again");
    await evaluate(`document.activeElement?.blur()`);
    await changesKey();
    await shown(["one - Project*", "Changes Project*"], "the Changes tab again");
    await press(`${title("Changes Project")}.closest('.flexlayout__tab_button').querySelector('.flexlayout__tab_button_trailing')`);
    await shown(["one - Project*"], "the Changes tab closed again");

    // A chat works in no project: its prompt has no Workspace chip, and the key opens nothing.
    await press(`document.querySelector('.project-action-row > button[data-scope=""] .tree-twist')`);
    await until(`!!${session("chat-1")}`, "the chats, opened by their chevron");
    await press(session("chat-1"), 2);
    await shown(["one - Project", "chat-1 - Chat*"], "a chat in front");
    await until(`${inPrompt} && !${chip}`, "the prompt of the chat, without changes");
    const before = await evaluate(tabs);
    await changesKey();
    await evaluate(frames);
    assert.deepEqual(await evaluate(tabs), before);
    assert.equal(await evaluate(`!!document.querySelector('.bp6-toast')`), false, "nothing is said either");
    assert.deepEqual(exceptions, []);
  }, new URL("./viewChangesKey.neoastra.mount.ts", import.meta.url));
});
