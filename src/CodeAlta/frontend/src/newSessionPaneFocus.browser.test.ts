import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "./browserTarget";
import { withSessionWindow } from "./sessionWindowHarness";
import { testLimit } from "./testTime";

// The window itself (main.tsx) over an isolated host whose projects are git repositories. The prompt of a new session
// is the tab shown once the keyboard is in it, as the pane of a session is: with the changes of its project beside it,
// the commands of the prompt act on it again as soon as the keyboard is back in it, without a click.
test("the prompt of a new session is the tab shown once the keyboard is in it, beside a tab that is no session", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true", settingsFixtureSecondProject: "true" }, async ({ command, evaluate, until, press, session, scope, title, exceptions }) => {
    const frames = `new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true)))))`;
    const draft = `document.querySelector('.session-workspace.blank-project')`;
    const fullPrompt = `document.querySelector('.expanded-prompt-dialog')`;
    const key = async (name: string, virtual: number) => {
      for (const type of ["rawKeyDown", "keyUp"]) await command("Input.dispatchKeyEvent", { type, key: name, code: name, windowsVirtualKeyCode: virtual });
    };

    await until(`!!${session("one")}`, "the window with its sessions");
    await press(scope("other"));
    await until(`!!${title("New session — Other project")} && !!${draft}?.querySelector('button.workspace-chip-changes')`, "the prompt of a new session of the other project, with its changes");
    // Its changes open beside it, and take the keyboard: the tab shown is the changes.
    await press(`${draft}.querySelector('button.workspace-chip-changes')`);
    await until(`!!${title("Changes Other project")}`, "the changes of the other project, beside the prompt");
    await press(title("Changes Other project"));
    await until(`!document.activeElement?.closest('.session-workspace')`, "the keyboard in the changes");
    // There, Full Prompt has no prompt to act on.
    await key("F6", 117);
    await evaluate(frames);
    assert.equal(await evaluate(`!!${fullPrompt}`), false, "no prompt in front while the changes are shown");

    // The keyboard goes back to the prompt without a click, as the Tab key takes it there: the prompt is in front again.
    await evaluate(`${draft}.querySelector('button.workspace-chip-changes').focus()`);
    await until(`!!document.activeElement?.closest('.session-workspace.blank-project')`, "the keyboard in the prompt of the new session");
    await key("F6", 117);
    await until(`!!${fullPrompt}`, "Full Prompt opens the prompt of the new session");
    assert.deepEqual(exceptions, []);
  }, new URL("./viewChangesKey.neoastra.mount.ts", import.meta.url));
});
