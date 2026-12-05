import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { withSessionWindow } from "../sessionWindowHarness";
import { pageWaitLimit, testLimit, testLimitRanOut } from "../testTime";

// The window itself (main.tsx) over an isolated host whose Pseudonymizer plugin the test turns on and off, as the switch
// of Settings > Plugins does: the menu of a project in the Explorer offers its pseudonymization while the plugin runs,
// and a project is pseudonymized from there without the window turning any plugin on.
test("the menu of a project offers its pseudonymization only while the Pseudonymizer plugin runs", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true" }, async ({ command, evaluate, until, press, session, scope, exceptions }) => {
    const entries = `[...document.querySelectorAll('.session-tab-popup [role="menuitem"]')].map(item => item.textContent.trim())`;
    const pseudonymization = (shown: readonly string[]) => shown.filter(text => text.startsWith("Pseudonymiz"));
    const form = `document.querySelector('.project-security-form')`;
    const frames = `new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true)))))`;
    // Opens the menu of the project as a person does, reads what it offers, and closes it.
    const menu = async () => {
      await press(scope("project"), 1, "right");
      await until(`${entries}.includes('Rename project…')`, "the menu of the project");
      const shown = await evaluate(entries) as string[];
      for (const type of ["rawKeyDown", "keyUp"]) await command("Input.dispatchKeyEvent", { type, key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
      await until(`!document.querySelector('.session-tab-popup')`, "the menu closed");
      return shown;
    };
    // The window learns from the host that the plugin runs or stopped: the menu is read until it says so.
    const menuWith = async (expected: string[], what: string) => {
      const end = Date.now() + pageWaitLimit;
      for (;;) {
        const shown = await menu();
        if (JSON.stringify(pseudonymization(shown)) === JSON.stringify(expected)) return;
        assert.ok(Date.now() < end, testLimitRanOut(pageWaitLimit, `${what}; the menu has: ${shown.join(" | ")}`));
      }
    };
    const choose = async (text: string) => {
      await press(scope("project"), 1, "right");
      await until(`${entries}.includes(${JSON.stringify(text)})`, `the menu of the project with ${text}`);
      await press(`[...document.querySelectorAll('.session-tab-popup [role="menuitem"]')].find(item => item.textContent.trim() === ${JSON.stringify(text)})`);
      await until(`!!${form}`, "the form of the pseudonymization");
    };

    await until(`!!${session("one")} && !!${scope("project")}`, "the project and its sessions in the Explorer");
    // The plugin is off, as it is until the user turns it on: the menu says nothing of it.
    const off = await menu();
    assert.deepEqual(pseudonymization(off), [], off.join(" | "));

    // Turned on, the host tells the window, and the menu offers it from then on. Its form opens beside the row.
    await evaluate(`pseudonymizerFixture.turn(true)`);
    await menuWith(["Pseudonymize the project…"], "the entry of the menu once the plugin runs");
    await choose("Pseudonymize the project…");

    // Turned off while its form is open, the form goes; turned on again, the form does not come back by itself.
    await evaluate(`pseudonymizerFixture.turn(false)`);
    await until(`!${form}`, "the form gone with the plugin");
    await menuWith([], "no entry once the plugin stopped");
    // Nothing is pressed meanwhile: a press beside a form that came back would close it.
    const reads = await evaluate(`pseudonymizerFixture.state.reads`) as number;
    await evaluate(`pseudonymizerFixture.turn(true)`);
    await until(`pseudonymizerFixture.state.reads > ${reads}`, "the window read that the plugin runs again");
    await evaluate(frames);
    assert.equal(await evaluate(`!!${form}`), false, "the form that was open does not come back with the plugin");
    await menuWith(["Pseudonymize the project…"], "the entry again");

    // The project is pseudonymized from the form: its choices saved, the project secure, and no plugin switched by the window.
    await choose("Pseudonymize the project…");
    const pseudonymize = `[...${form}.querySelectorAll('button')].find(button => button.textContent.trim() === 'Pseudonymize' && !button.disabled)`;
    await until(`!!${pseudonymize}`, "the models read, the button ready");
    await press(pseudonymize);
    await until(`pseudonymizerFixture.state.secure.has('project') && ${form}?.getAttribute('aria-label') === 'Pseudonymization of Project' && !${form}.querySelector('.bp6-loading')`,
      "the project pseudonymized, its form showing what it chose, nothing busy");
    assert.equal(await evaluate(`pseudonymizerFixture.state.values.get('project/plugins.pseudonymizer.language')`), '"english"');
    assert.deepEqual(await evaluate(`pseudonymizerFixture.state.pluginSwitches`), []);
    await press(`[...${form}.querySelectorAll('button')].find(button => button.textContent.trim() === 'Close')`);
    await until(`!${form}`, "the form closed");
    // The same entry changes its choices from then on.
    await menuWith(["Pseudonymization…"], "the entry of a pseudonymized project");

    // Its repository is pseudonymized too: stopping the project leaves it pseudonymized, and the form says so and why.
    await evaluate(`pseudonymizerFixture.state.repository = true`);
    await choose("Pseudonymization…");
    const button = (text: string) => `[...${form}.querySelectorAll('button')].find(button => button.textContent.trim() === ${JSON.stringify(text)} && !button.disabled)`;
    await until(`!!${button("Stop pseudonymizing…")}`, "the form of the pseudonymized project, ready");
    await press(button("Stop pseudonymizing…"));
    await until(`!!${button("Stop pseudonymizing")}`, "the question before it stops");
    await press(button("Stop pseudonymizing"));
    await until(`[...${form}.querySelectorAll('[role="alert"]')].some(alert => alert.textContent.includes('still pseudonymized: a project that contains it says so'))`, "the form says that the project is still pseudonymized, and why");
    assert.equal(await evaluate(`!!${form}.querySelector('.project-security-confirm')`), false, "the question is not asked again");
    assert.equal(await evaluate(`pseudonymizerFixture.state.secure.has('project')`), true);
    assert.equal(await evaluate(`[...document.querySelectorAll('.bp6-toast')].some(toast => toast.textContent.includes('no longer pseudonymized'))`), false, "nothing says it stopped");
    assert.deepEqual(exceptions, []);
  }, new URL("./projectSecurityMenu.neoastra.mount.ts", import.meta.url));
});
