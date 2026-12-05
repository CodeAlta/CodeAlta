import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { withSessionWindow } from "../sessionWindowHarness";
import { testLimit } from "../testTime";

// The real window: the search of Settings and its navigation open Settings > Models on the tab that holds what they name.
test("the search of Settings opens Models on the tab of the setting it finds, and the navigation on the list of the models", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true" }, async ({ command, evaluate, until, exceptions }) => {
    const handled = () => evaluate(`new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))`);
    const type = async (text: string) => { for (const character of text) await command("Input.dispatchKeyEvent", { type: "char", text: character }); await handled(); };
    const key = async (name: string, code: number) => {
      await command("Input.dispatchKeyEvent", { type: "rawKeyDown", key: name, code: name, windowsVirtualKeyCode: code });
      await command("Input.dispatchKeyEvent", { type: "keyUp", key: name, code: name, windowsVirtualKeyCode: code });
      await handled();
    };
    const tab = `document.querySelector('.settings-dialog-content .models-panel')?.dataset.modelsPanel`;
    const glowing = `document.querySelector('.settings-dialog-content [data-glow]')?.getAttribute('data-setting')`;
    // Searches Settings for a setting and opens the first result.
    const open = async (query: string) => {
      // What is typed takes the place of what the search held.
      await evaluate("(() => { const input = document.querySelector('.settings-search-field input'); input.focus(); input.select(); })()");
      await type(query);
      await until(`document.querySelector('.settings-search-field input').value === ${JSON.stringify(query)} && !!document.querySelector('.settings-search-results')`, `the results for "${query}"`);
      await key("Enter", 13);
    };

    await until("!!document.querySelector('button.activity-settings')", "the window");
    await evaluate("document.querySelector('button.activity-settings').click()");
    await until("!!document.activeElement?.closest('.settings-search-field')", "Settings, in its search");

    // A setting of the fallback is on the Tiers tab, Adaptive on its own tab.
    await open("resume when the limit resets");
    await until(`document.querySelector('.settings-dialog-content h1')?.textContent === 'Models' && ${tab} === 'tiers'`, "the Tiers tab of Models");
    await until(`(${glowing} ?? '').split(' ').includes('models.fallback.resume')`, "the fallback, which glows");
    // The tab shows the tiers the host holds, none here, and what is changed on it is saved and said by its status.
    const selectedTab = "[...document.querySelector('.settings-dialog-content [role=\"tab\"][aria-selected=\"true\"]').querySelectorAll('span[class^=\"space-section-tab-\"]')].map(part => part.textContent).join(': ')";
    assert.equal(await evaluate(selectedTab), "Tiers: 0 models");
    await evaluate("document.querySelector('.settings-dialog-content .model-tier-fallback .bp6-switch input').click()");
    await until(`${selectedTab} === 'Tiers: 0 models · fallback on'`, "the fallback turned on, saved by the host");
    await open("set up adaptive");
    await until(`${tab} === 'adaptive'`, "the Adaptive tab of Models");
    await until(`${glowing} === 'models.adaptive'`, "Adaptive, which glows");

    // The page of the navigation is the list of the models, whatever tab it was left on.
    await evaluate("document.querySelector('.settings-dialog-navigation button[data-settings-section=\"models\"]').click()");
    await until(`${tab} === 'models' && document.querySelectorAll('.settings-dialog-content .model-list tr[data-row-key]').length === 2`, "the Models tab, with the models of the provider");

    // From another page, the setting of the model list of the prompt opens Models on its first tab, where it is.
    await evaluate("document.querySelector('.settings-dialog-navigation button[data-settings-section=\"general\"]').click()");
    await until("document.querySelector('.settings-dialog-content h1')?.textContent === 'General'", "another page of Settings");
    await open("models shown in the model list of the prompt");
    await until(`${tab} === 'models' && ${glowing} === 'models.picker_rows'`, "the setting of the Models tab, which glows");
    assert.deepEqual(exceptions, []);
  });
});
