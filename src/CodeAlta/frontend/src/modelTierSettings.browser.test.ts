import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas } from "./statistics/browserHarness";
import { testLimit } from "./testTime";

const rows = (scope: string, tier: string) =>
  `[...document.querySelectorAll('#${scope} section.model-tier[aria-label="${tier}"] .model-tier-target')].map(row => row.querySelector('.model-tier-model').title.split('\\n')[1] + ' ' + [...row.querySelectorAll('.model-tier-effort')].map(chip => chip.textContent).join(','))`;
const item = (name: string) => `[...document.querySelectorAll('.model-tier-add .bp6-menu-item')].find(entry => entry.querySelector('.bp6-text-overflow-ellipsis')?.textContent === ${JSON.stringify(name)})`;

test("a row of the tiers changes its model in its place, keeping the efforts the new model offers", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector('#space .model-tier-target')`, "the tiers of the space");
    assert.deepEqual(await page.evaluate(rows("global", "Complex")), ["claude-code:opus High,XHigh", "codex:gpt-6.1 XHigh", "gone:m "]);

    // The button of a row opens the picker of "Add a model": the models of the tier are not offered again, its own is marked.
    await page.click('#global [aria-label="Change the model of Opus"]');
    await page.until(`${item("Sonnet")}`, "the picker of the row");    assert.equal(await page.evaluate(`${item("GPT-6.1")}.classList.contains('bp6-disabled')`), true, "a model the tier has is not offered");
    assert.equal(await page.evaluate(`${item("Opus")}.classList.contains('bp6-disabled')`), false);
    assert.equal(await page.evaluate(`${item("Opus")}.classList.contains('bp6-active')`), true, "the row's own model is marked");
    await page.clickText('.model-tier-add .bp6-menu-item .bp6-text-overflow-ellipsis', 'Sonnet');
    // Sonnet takes the place of Opus with the effort it offers too; XHigh, which it does not, is left.
    await page.until(`tiersFixture.saved.length === 1`, "the save of the change");
    assert.deepEqual(await page.evaluate(rows("global", "Complex")), ["claude-code:sonnet High", "codex:gpt-6.1 XHigh", "gone:m "]);
    assert.deepEqual(await page.evaluate(`tiersFixture.saved[0].tiers[0].targets.map(target => target.modelId + ':' + target.reasoning.join(','))`), ["sonnet:High", "gpt-6.1:XHigh", "m:"]);
    assert.equal(await page.evaluate(`tiersFixture.saved[0].spaceId`), null);
    await page.until(`document.activeElement?.getAttribute('aria-label') === 'Change the model of Sonnet'`, "the focus back on the button of the row");

    // The keyboard: Enter opens the picker, Escape closes it and gives the focus back to the button; Space opens it too.
    await page.evaluate(`document.querySelector('#global [aria-label="Change the model of GPT-6.1"]').focus()`);
    await page.key('Enter', 13, '\r');
    await page.until(`document.activeElement?.getAttribute('aria-label') === 'Search models'`, "the search of the picker");
    await page.key('Escape', 27);
    await page.until(`!document.querySelector('.model-tier-add') && document.activeElement?.getAttribute('aria-label') === 'Change the model of GPT-6.1'`, "the picker closed, the focus on its button");
    await page.command("Input.dispatchKeyEvent", { type: "keyDown", key: " ", code: "Space", windowsVirtualKeyCode: 32, text: " " });
    await page.command("Input.dispatchKeyEvent", { type: "keyUp", key: " ", code: "Space", windowsVirtualKeyCode: 32 });
    await page.until(`document.activeElement?.getAttribute('aria-label') === 'Search models'`, "the picker opened with Space");
    await page.key('Escape', 27);
    await page.until(`!document.querySelector('.model-tier-add')`, "the picker closed");
    assert.equal(await page.evaluate(`tiersFixture.saved.length`), 1, "looking changes nothing");

    // A row whose provider is not configured is fixed in its place; with no effort to keep, it starts with the model's.
    assert.equal(await page.evaluate(`document.querySelector('#global [aria-label="Change the model of m"] [data-missing="true"]') !== null`), true);
    await page.click('#global [aria-label="Change the model of m"]');
    await page.clickText('.model-tier-add .bp6-menu-item .bp6-text-overflow-ellipsis', 'GPT-6.2');
    await page.until(`tiersFixture.saved.length === 2`, "the save of the fixed row");
    assert.deepEqual(await page.evaluate(rows("global", "Complex")), ["claude-code:sonnet High", "codex:gpt-6.1 XHigh", "codex:gpt-6.2 Low"]);
    assert.equal(await page.evaluate(`document.querySelector('#global [data-missing="true"]')`), null);

    // The own tiers of a space: the second row changes in its place and keeps both of its efforts, in their order.
    assert.deepEqual(await page.evaluate(rows("space", "Quick")), ["claude-code:haiku Low", "codex:gpt-6.1 Medium,High"]);
    await page.click('#space [aria-label="Change the model of GPT-6.1"]');
    await page.clickText('.model-tier-add .bp6-menu-item .bp6-text-overflow-ellipsis', 'Sonnet');
    await page.until(`tiersFixture.saved.length === 3`, "the save of the space");
    assert.deepEqual(await page.evaluate(rows("space", "Quick")), ["claude-code:haiku Low", "claude-code:sonnet Medium,High"]);
    assert.equal(await page.evaluate(`tiersFixture.saved[2].spaceId`), "business");
    assert.equal(await page.evaluate(`tiersFixture.saved[2].useGlobal`), false);
    // The global tiers are left as they were.
    assert.deepEqual(await page.evaluate(rows("global", "Complex")), ["claude-code:sonnet High", "codex:gpt-6.1 XHigh", "codex:gpt-6.2 Low"]);
    assert.deepEqual(page.problems, []);
  }, { entry: "../modelTierSettings.mount.tsx", fixture: "tiersFixture", rpcFixture: "../demo-api.ts", width: 1400, height: 900 });
});

test("a save that answers once another space is shown is kept for its space, and does not show in the other", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector('#shown .model-tier-target')`, "the tiers of the space shown");
    assert.deepEqual(await page.evaluate(rows("shown", "Quick")), ["claude-code:haiku Low", "codex:gpt-6.1 Medium,High"]);
    // The fallback of Business is turned on, and Personal is opened before the host answers.
    await page.evaluate(`tiersFixture.holdSaves = true`);
    await page.click('#shown .model-tier-fallback label.bp6-switch');
    await page.until(`tiersFixture.pendingSaves.length === 1`, "the save of Business, which waits");
    await page.evaluate(`tiersFixture.showSpace('personal')`);
    await page.until(`${rows("shown", "Quick")}.join() === 'claude-code:sonnet Low'`, "the tiers of Personal");
    await page.evaluate(`tiersFixture.holdSaves = false; tiersFixture.pendingSaves.shift()()`);
    // The answer is kept for Business, whose own editor shows it...
    await page.until(`document.querySelector('#space .model-tier-fallback input').checked`, "the fallback of Business, saved");
    // ...and Personal still shows its own tiers and its own fallback, once it is read again after that save.
    await page.until(`${rows("shown", "Quick")}.join() === 'claude-code:sonnet Low'`, "the tiers of Personal, still its own");
    assert.equal(await page.evaluate(`document.querySelector('#shown .model-tier-fallback input').checked`), false);
    // A change of Personal saves the tiers of Personal, not those of Business.
    await page.click('#shown .model-tier-fallback label.bp6-switch');
    await page.until(`tiersFixture.saved.length === 2`, "the save of Personal");
    assert.deepEqual(await page.evaluate(`[tiersFixture.saved[1].spaceId, tiersFixture.saved[1].tiers.flatMap(list => list.targets.map(target => target.modelId)).join()]`), ["personal", "sonnet"]);
    await page.evaluate(`tiersFixture.showSpace('business')`);
    await page.until(`${rows("shown", "Quick")}.length === 2 && document.querySelector('#shown .model-tier-fallback input').checked`, "Business again, as it was saved");
    assert.deepEqual(page.problems, []);
  }, { entry: "../modelTierSettings.mount.tsx", fixture: "tiersFixture", rpcFixture: "../demo-api.ts", width: 1400, height: 1100 });
});

const frames = `new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))`;
const tierOptions = { entry: "../modelTierSettings.mount.tsx", fixture: "tiersFixture", rpcFixture: "../demo-api.ts", width: 1400, height: 1300 };

test("the answer of an older save never replaces a newer one, also once another space is shown", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector('#shown .model-tier-target')`, "the tiers of the space shown");
    const fallback = (scope: string) => `[...document.querySelectorAll('#${scope} .model-tier-fallback input')].slice(0, 2).map(input => input.checked)`;
    // Two changes of Business, whose answers wait: the fallback on, then without the quota.
    await page.evaluate(`tiersFixture.holdSaves = true`);
    await page.click('#shown .model-tier-fallback label.bp6-switch');
    await page.until(`tiersFixture.pendingSaves.length === 1 && document.querySelector('#shown .model-tier-triggers')`, "the first change, shown while it waits");
    await page.click('#shown .model-tier-triggers label.bp6-checkbox');
    await page.until(`tiersFixture.pendingSaves.length === 2`, "the second change");
    assert.deepEqual(await page.evaluate(fallback("shown")), [true, false]);
    // The second answers first: it is what the host holds.
    await page.evaluate(`tiersFixture.pendingSaves[1]()`);
    await page.until(`${fallback("space")}.join() === 'true,false'`, "the newer save, kept");
    // The first answers once Personal is shown: it is older than what is kept, for Business as for anything.
    await page.evaluate(`tiersFixture.showSpace('personal')`);
    await page.until(`${rows("shown", "Quick")}.join() === 'claude-code:sonnet Low'`, "the tiers of Personal");
    await page.evaluate(`tiersFixture.holdSaves = false; tiersFixture.pendingSaves[0]()`);
    await page.evaluate(frames);
    assert.deepEqual(await page.evaluate(fallback("space")), [true, false], "the older answer does not come back");
    await page.evaluate(`tiersFixture.showSpace('business')`);
    await page.until(`${fallback("shown")}.join() === 'true,false'`, "Business, as its last change left it");
    assert.equal(await page.evaluate(`tiersFixture.saved.length`), 2);
    assert.deepEqual(page.problems, []);
  }, tierOptions);
});

test("a change that is not saved shows the tiers as the host has them now, not as they were before it", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector('#shown .model-tier-target')`, "the tiers of the space shown");
    await page.evaluate(`tiersFixture.holdSaves = true; tiersFixture.failSaves = true`);
    await page.click('#shown .model-tier-fallback label.bp6-switch');
    await page.until(`tiersFixture.pendingSaves.length === 1`, "the change, which waits");
    // Another writer changes the tiers of the space meanwhile, and the window reads them.
    await page.evaluate(`tiersFixture.writeQuick('business', 'sonnet')`);
    await page.until(`${rows("space", "Quick")}.join() === 'claude-code:sonnet Low'`, "the tiers another writer saved");
    assert.equal(await page.evaluate(`document.querySelector('#shown .model-tier-fallback input').checked`), true, "the change still shows while it waits");
    // The host refuses the change: the tiers shown are the ones it holds now.
    await page.evaluate(`tiersFixture.holdSaves = false; tiersFixture.failSaves = false; tiersFixture.pendingSaves.shift()()`);
    await page.until(`document.querySelector('#shown [role="alert"]')?.textContent.includes('were not saved')`, "the change that was not saved");
    assert.deepEqual(await page.evaluate(rows("shown", "Quick")), ["claude-code:sonnet Low"]);
    assert.equal(await page.evaluate(`document.querySelector('#shown .model-tier-fallback input').checked`), false);
    // The next change saves those tiers, not the ones the first change started from.
    await page.click('#shown .model-tier-fallback label.bp6-switch');
    await page.until(`tiersFixture.saved.length === 2`, "the next change");
    assert.deepEqual(await page.evaluate(`[tiersFixture.saved[1].fallback.enabled, tiersFixture.saved[1].tiers.flatMap(list => list.targets.map(target => target.modelId)).join()]`), [true, "sonnet"]);
    assert.deepEqual(page.problems, []);
  }, tierOptions);
});

test("while a space goes back to the global tiers, the tiers it leaves are not offered to be changed", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector('#choice .model-tier-settings .model-tier-target') && document.querySelector('#choice select').value === 'space'`, "a space with tiers of its own");
    await page.evaluate(`tiersFixture.holdSaves = true`);
    // The list of a native select is drawn and driven by the system: the option is chosen as the list does it.
    await page.evaluate(`(() => { const select = document.querySelector('#choice select');
      Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, 'value').set.call(select, 'global');
      select.dispatchEvent(new Event('change', { bubbles: true })); })()`);
    await page.until(`tiersFixture.pendingSaves.length === 1 && !document.querySelector('#choice .model-tier-settings')`, "the choice, which waits, without the tiers it leaves");
    // A change of those tiers would be saved after the choice, and give the space its own tiers again.
    assert.equal(await page.evaluate(`document.querySelector('#choice select').disabled`), true);
    assert.equal(await page.evaluate(`document.querySelector('#choice input, #choice button')`), null);
    await page.evaluate(`tiersFixture.holdSaves = false; tiersFixture.pendingSaves.shift()()`);
    await page.until(`document.querySelector('#choice select').value === 'global' && !document.querySelector('#choice select').disabled`, "the space on the global tiers");
    assert.equal(await page.evaluate(`document.querySelector('#choice .model-tier-settings')`), null);
    assert.deepEqual(await page.evaluate(`tiersFixture.saved.map(request => [request.spaceId, request.useGlobal])`), [["client", true]]);
    assert.deepEqual(page.problems, []);
  }, tierOptions);
});

test("the tiers of a space offer its providers and have their own fallback; the global ones name the spaces of a provider", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector('#space .model-tier-target')`, "the tiers of the space");
    const heading = (name: string) => `[...document.querySelectorAll('.model-tier-add .bp6-menu-header')].find(entry => entry.textContent.includes(${JSON.stringify(name)}))?.querySelector('.model-tier-provider-note')?.textContent ?? null`;

    // A target of the space whose provider it has not got is said; the picker offers only the providers of the space.
    assert.equal(await page.evaluate(`document.querySelector('#space [aria-label="Change the model of GPT-6.1"] .model-tier-provider').textContent`), "Codex · Not in this space");
    assert.equal(await page.evaluate(`document.querySelector('#space [aria-label="Change the model of GPT-6.1"] [data-outside="true"]') !== null`), true);
    await page.click('#space [aria-label="Add a model to Complex"]');
    await page.until(`${item("Work Opus")}`, "the picker of the space");
    assert.equal(await page.evaluate(`${item("GPT-6.2")} === undefined`), true, "Codex is not a provider of Business");
    assert.equal(await page.evaluate(heading("Work Claude")), null, "a provider of the space is not marked in it");
    await page.clickText('.model-tier-add .bp6-menu-item .bp6-text-overflow-ellipsis', 'Work Opus');
    await page.until(`tiersFixture.saved.length === 1`, "the save of the space");
    assert.deepEqual(await page.evaluate(rows("space", "Complex")), ["work-claude:work-opus High"]);
    assert.equal(await page.evaluate(`tiersFixture.saved[0].spaceId`), "business");

    // The fallback of the space is its own: turning it on saves it with the tiers of the space, not the global one.
    await page.click('#space .model-tier-fallback label.bp6-switch');
    await page.until(`tiersFixture.saved.length === 2`, "the save of the fallback of the space");
    assert.deepEqual(await page.evaluate(`[tiersFixture.saved[1].spaceId, tiersFixture.saved[1].fallback.enabled, tiersFixture.saved[1].tiers[0].targets.length]`), ["business", true, 1]);
    await page.until(`document.querySelector('#space .model-tier-triggers')`, "the failures of the space's fallback");
    assert.equal(await page.evaluate(`document.querySelector('#global .model-tier-fallback input').checked`), false, "the global fallback stays off");

    // With the fallback on quota, the space can resume a session when the limit resets, and say how many times in a row.
    await page.click('#space .model-tier-resume label.bp6-switch');
    await page.until(`tiersFixture.saved.length === 3`, "the save of the resume of the space");
    assert.deepEqual(await page.evaluate(`[tiersFixture.saved[2].spaceId, tiersFixture.saved[2].fallback.resume, tiersFixture.saved[2].fallback.maxResumes]`), ["business", true, 5]);
    await page.until(`document.querySelector('#space [aria-label="Automatic resumes in a row"]')`, "the number of resumes in a row");
    await page.click('#space .model-tier-max-resumes .bp6-numeric-input .bp6-button-group button');
    await page.until(`tiersFixture.saved.length === 4`, "the save of the number of resumes");
    assert.equal(await page.evaluate(`tiersFixture.saved[3].fallback.maxResumes`), 6);

    // The global tiers, the usual settings of every space, offer every provider and name the spaces of those not in all.
    await page.until(`!document.querySelector('.model-tier-add')`, "the picker of the space closed");
    await page.click('#global [aria-label="Add a model to Standard"]');
    await page.until(`${item("Work Opus")} && ${item("GPT-6.2")}`, "the picker of the global tiers, with every provider");
    assert.equal(await page.evaluate(heading("Work Claude")), "Only in Business");
    assert.equal(await page.evaluate(heading("Codex")), "Only in Personal");
    await page.key('Escape', 27);
    await page.until(`!document.querySelector('.model-tier-add')`, "the picker closed");
    assert.equal(await page.evaluate(`document.querySelector('#global [aria-label="Change the model of GPT-6.1"] .model-tier-provider').textContent`), "Codex · Only in Personal");
    assert.deepEqual(page.problems, []);
  }, { entry: "../modelTierSettings.mount.tsx", fixture: "tiersFixture", rpcFixture: "../demo-api.ts", width: 1400, height: 900 });
});

test("custom tier metadata, order and model moves are saved in the selected scope", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    async function add(name: string, label: string) {
      await page.click("#space .model-tier-add-tier");
      await page.until('document.querySelector("#model-tier-name")', "the custom tier dialog");
      await page.click("#model-tier-name");
      await page.type(name);
      await page.click("#model-tier-label");
      await page.type(label);
      await page.click("#model-tier-description");
      await page.type("Review the change.");
      await page.clickText(".model-tier-dialog button", "Add tier");
    }

    await add("review", "Review");
    await page.until('tiersFixture.saved.length === 1', "the custom tier save");
    assert.deepEqual(await page.evaluate('tiersFixture.saved[0].tiers.at(-1)'), {
      tier: "review", builtIn: false, label: "Review", description: "Review the change.", targets: [], choice: null,
    });
    assert.equal(await page.evaluate('tiersFixture.saved[0].spaceId'), "business");
    assert.equal(await page.evaluate('document.querySelector("#global [data-custom]")'), null);

    await add("local", "Local");
    await page.click('#space [aria-label="Move Local earlier"]');
    await page.until('tiersFixture.saved.length === 3', "the tier reorder");
    assert.deepEqual(await page.evaluate('tiersFixture.saved[2].tiers.map(entry => entry.tier)'), ["complex", "standard", "quick", "local", "review"]);

    await page.click('#space [aria-label="Edit Local"]');
    await page.until('document.querySelector("#model-tier-name")?.disabled', "the fixed name in the edit dialog");
    await page.click("#model-tier-label");
    await page.evaluate('document.querySelector("#model-tier-label").select()');
    await page.type("Local checks");
    await page.clickText(".model-tier-dialog button", "Save");
    await page.until(`document.querySelector('#space [aria-label="Local checks"]')`, "the updated label");

    await page.evaluate(`document.querySelector('#space [aria-label="Move Haiku"]').focus()`);
    await page.command("Input.dispatchKeyEvent", { type: "keyDown", key: "ArrowRight", code: "ArrowRight", windowsVirtualKeyCode: 39, modifiers: 1 });
    await page.command("Input.dispatchKeyEvent", { type: "keyUp", key: "ArrowRight", code: "ArrowRight", windowsVirtualKeyCode: 39, modifiers: 1 });
    await page.until(`${rows("space", "Local checks")}.length === 1`, "the model moved into a custom tier");
    assert.deepEqual(await page.evaluate(rows("space", "Local checks")), ["claude-code:haiku Low"]);

    await page.click('#space [aria-label="Remove the tier Local checks"]');
    await page.until('document.querySelector(".bp6-alert")', "confirmation before deleting a tier that has a model");
    assert.deepEqual(await page.evaluate(rows("space", "Local checks")), ["claude-code:haiku Low"]);
    await page.clickText(".bp6-alert button", "Remove");
    await page.until(`tiersFixture.saved.length === 6 && !document.querySelector('#space [aria-label="Local checks"]')`, "the custom tier deletion");
    assert.deepEqual(await page.evaluate('tiersFixture.saved[5].tiers.map(entry => entry.tier)'), ["complex", "standard", "quick", "review"]);
    assert.deepEqual(page.problems, []);
  }, tierOptions);
});
