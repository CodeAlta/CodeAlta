import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { withSessionWindow } from "../sessionWindowHarness";
import { pageWaitLimit, testLimit, testLimitRanOut } from "../testTime";

// The window itself (main.tsx) over an isolated host whose Pseudonymizer plugin the test turns on and off, as the switch
// of Settings > Plugins does: the menu of a project in the Explorer offers its pseudonymization while the plugin runs.
test("the menu of a project offers its pseudonymization only while the Pseudonymizer plugin runs", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true" }, async ({ command, evaluate, until, press, session, scope, exceptions }) => {
    const entries = `[...document.querySelectorAll('.session-tab-popup [role="menuitem"]')].map(item => item.textContent.trim())`;
    const pseudonymization = (shown: readonly string[]) => shown.filter(text => text.startsWith("Pseudonymiz"));
    // Opens the menu of the project as a person does, reads what it offers, and closes it.
    const menu = async () => {
      await press(scope("project"), 1, "right");
      await until(`${entries}.includes('Rename project…')`, "the menu of the project");
      const shown = await evaluate(entries) as string[];
      for (const type of ["rawKeyDown", "keyUp"]) await command("Input.dispatchKeyEvent", { type, key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
      await until(`!document.querySelector('.session-tab-popup')`, "the menu closed");
      return shown;
    };

    await until(`!!${session("one")} && !!${scope("project")}`, "the project and its sessions in the Explorer");
    // The plugin is off, as it is until the user turns it on: the menu says nothing of it.
    const off = await menu();
    assert.deepEqual(pseudonymization(off), [], off.join(" | "));

    // Turned on, the host tells the window, and the menu offers it from then on.
    await evaluate(`pseudonymizerFixture.turn(true)`);
    const end = Date.now() + pageWaitLimit;
    let on = await menu();
    while (pseudonymization(on).length === 0) {
      assert.ok(Date.now() < end, testLimitRanOut(pageWaitLimit, `the entry of the menu once the plugin runs; the menu has: ${on.join(" | ")}`));
      on = await menu();
    }
    assert.deepEqual(pseudonymization(on), ["Pseudonymize the project…"]);
    // Its form opens beside the row of the project.
    await press(scope("project"), 1, "right");
    await until(`${entries}.includes('Pseudonymize the project…')`, "the menu of the project");
    await press(`[...document.querySelectorAll('.session-tab-popup [role="menuitem"]')].find(item => item.textContent.trim() === 'Pseudonymize the project…')`);
    await until(`!!document.querySelector('.project-security-form')`, "the form of the pseudonymization");

    // Turned off while its form is open: the form goes, and the menu no longer offers it.
    await evaluate(`pseudonymizerFixture.turn(false)`);
    await until(`!document.querySelector('.project-security-form')`, "the form closed with the plugin");
    const again = await menu();
    assert.deepEqual(pseudonymization(again), [], again.join(" | "));
    assert.deepEqual(exceptions, []);
  }, new URL("./projectSecurityMenu.neoastra.mount.ts", import.meta.url));
});
