import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas, type Page } from "./statistics/browserHarness";
import { testLimit } from "./testTime";

const options = { entry: "../modelCatalog.mount.tsx", fixture: "catalogFixture", rpcFixture: "../demo-api.ts", width: 1600, height: 1000, ratio: 1.5,
  styles: ["../spaces/spaces.css", "../fleet/console/fleetConsole.css", "../modelCatalog/modelCatalog.css"] };

// The models the list shows, in its order; and the headings of its groups.
const shownModels = `[...document.querySelectorAll('.model-list tr[data-row-key]')].map(row => row.dataset.model)`;
const groups = `[...document.querySelectorAll('.model-list .fleet-table-group')].map(row => row.dataset.group)`;
const headers = `[...document.querySelectorAll('.model-list thead th')].map(cell => cell.dataset.column)`;
const total = `document.querySelector('.model-list .fleet-filters-total').textContent`;
const tab = `document.querySelector('.models-panel').dataset.modelsPanel`;
const listed = (page: Page) => page.until(`${shownModels}.length === 5`, "the models of both providers");
const menuItem = (text: string) => `[...document.querySelectorAll('.bp6-menu-item')].find(item => item.querySelector('.bp6-text-overflow-ellipsis')?.textContent === ${JSON.stringify(text)})`;
async function choose(page: Page, button: string, item: string) {
  await page.click(button);
  await page.clickText(".fleet-filters-menu .bp6-menu-item .bp6-text-overflow-ellipsis", item);
}
async function closeMenu(page: Page) {
  await page.key("Escape", 27);
  await page.until(`!document.querySelector('.fleet-filters-menu')`, "the menu closed");
}

test("Models has three tabs, each with its status; the keyboard moves between them and a link opens one", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await listed(page);
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.models-tabs [role="tab"]')].map(tab => [tab.querySelector('.space-section-tab-title').textContent, tab.querySelector('.space-section-tab-status')?.textContent ?? null, tab.getAttribute('aria-selected')])`),
      [["Models", "5", "true"], ["Tiers", "1 model · fallback on", "false"], ["Adaptive", "Enabled", "false"]]);
    assert.equal(await page.evaluate(tab), "models", "the list of the models comes first");

    // Right, End and Home move the selection and the focus, as in a list of tabs.
    await page.evaluate(`document.querySelector('[data-models-tab="models"]').focus()`);
    await page.key("ArrowRight", 39);
    await page.until(`${tab} === 'tiers' && document.activeElement?.dataset.modelsTab === 'tiers'`, "the Tiers tab");
    assert.equal(await page.evaluate(`!!document.querySelector('.models-panel .model-tier-settings') && !document.querySelector('.models-panel .adaptive-settings') && !document.querySelector('.model-list')`), true,
      "the tiers and the fallback have a tab of their own");
    assert.equal(await page.evaluate(`document.querySelector('.models-panel section.model-tier[aria-label="Complex"] .model-tier-model strong').textContent`), "first-mini");
    await page.key("End", 35);
    await page.until(`${tab} === 'adaptive' && document.activeElement?.dataset.modelsTab === 'adaptive'`, "the Adaptive tab");
    assert.equal(await page.evaluate(`!!document.querySelector('.models-panel .adaptive-settings [data-level="medium"][data-set="true"]') && !document.querySelector('.models-panel .model-tier-settings')`), true);
    await page.key("ArrowRight", 39);
    await page.until(`${tab} === 'models'`, "the first tab after the last");
    await page.key("ArrowLeft", 37);
    await page.until(`${tab} === 'adaptive'`, "the last tab before the first");
    await page.key("Home", 36);
    await page.until(`${tab} === 'models' && document.querySelector('.model-list')`, "the Models tab");

    // A link, the search of Settings or \`alta settings open\` opens a tab; asked again, it opens again.
    await page.evaluate(`catalogFixture.open('adaptive')`);
    await page.until(`${tab} === 'adaptive'`, "the tab a link asks for");
    await page.click('[data-models-tab="tiers"]');
    await page.until(`${tab} === 'tiers'`, "the tab that is clicked");
    await page.evaluate(`catalogFixture.open('adaptive')`);
    await page.until(`${tab} === 'adaptive'`, "the same tab asked for again");
    // The settings the search finds are on the tab it opens.
    assert.equal(await page.evaluate(`!!document.querySelector('.models-panel [data-setting~="models.adaptive"]')`), true);
    await page.evaluate(`catalogFixture.open('tiers')`);
    await page.until(`document.querySelector('.models-panel [data-setting~="models.tiers"]') && document.querySelector('.models-panel [data-setting~="models.fallback.resume"]')`, "the settings of the Tiers tab");
    await page.evaluate(`catalogFixture.open('models')`);
    await page.until(`document.querySelector('.models-panel [data-setting~="models.picker_rows"]')`, "the setting of the Models tab");
  }, options);
});

test("the list of the models fills its tab, filters, sorts, groups and chooses its columns, and remembers them", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await listed(page);
    // The table takes the height the tab has left, down to the line under it: the page itself does not scroll.
    assert.deepEqual(await page.evaluate(`(() => { const main = document.querySelector('.models-settings'), frame = document.querySelector('.model-list .fleet-table-frame').getBoundingClientRect(),
      footer = document.querySelector('.model-list-footer').getBoundingClientRect(), content = document.querySelector('.settings-dialog-content');
      return [main.scrollHeight <= main.clientHeight, content.scrollHeight <= content.clientHeight, frame.height > innerHeight * 0.6, Math.round(footer.top - frame.bottom) <= 10, footer.bottom <= innerHeight]; })()`),
      [true, true, true, true, true]);

    // Grouped by provider at first: a heading per provider, with the number of its models; no Provider column.
    assert.deepEqual(await page.evaluate(groups), ["first", "second"]);
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.model-list .fleet-table-group .model-list-group')].map(group => group.textContent)`), ["first3", "second2"]);
    assert.deepEqual(await page.evaluate(shownModels), ["first-retired", "first-mini", "first-old", "second-retired", "second-mini"]);
    assert.deepEqual(await page.evaluate(headers), ["model", "id", "context", "output", "inputPrice", "outputPrice", "reasoning", "tools", "image"]);
    assert.equal(await page.evaluate(total), "5 in all");
    assert.equal(await page.evaluate(`document.querySelector('.model-list tr[data-model="first-old"] .model-list-deprecated').textContent`), "Deprecated");

    // The facets say how many models each value has; they narrow together, and with the text.
    await page.click('.model-list [data-facet="provider"]');
    await page.until(menuItem("second"), "the providers of the filter");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.fleet-filters-menu .bp6-menu-item')].map(item => item.textContent)`), ["first3", "second2"]);
    await page.clickText(".fleet-filters-menu .bp6-menu-item .bp6-text-overflow-ellipsis", "second");
    await page.until(`${shownModels}.length === 2`, "the models of one provider");
    await page.clickText(".fleet-filters-menu .bp6-menu-item .bp6-text-overflow-ellipsis", "first");
    await page.until(`${shownModels}.length === 5`, "the models of several providers at once");
    await closeMenu(page);
    await choose(page, '.model-list [data-facet="capability"]', "Reasoning");
    await page.until(`${shownModels}.join() === 'first-retired,first-mini,second-mini'`, "the models that reason");
    await page.clickText(".fleet-filters-menu .bp6-menu-item .bp6-text-overflow-ellipsis", "Image input");
    await page.until(`${shownModels}.join() === 'first-retired,second-mini'`, "the models that reason and take images: a model has every capability chosen");
    await closeMenu(page);
    assert.equal(await page.evaluate(total), "2 of 5");
    await page.click(".model-list .fleet-filters-search input");
    await page.type("second");
    await page.until(`${shownModels}.join() === 'second-mini'`, "the text and the filters together");
    await page.clickText(".model-list .fleet-filters .bp6-button", "Clear");
    await page.until(`${shownModels}.length === 5`, "every model again");

    // Deprecated models are hidden or shown alone; the models the tiers and Adaptive use; open weights and a known price.
    await choose(page, '.model-list [data-facet="status"]', "Current");
    await page.until(`${shownModels}.length === 4 && !${shownModels}.includes('first-old')`, "the deprecated model hidden");
    await page.clickText(".fleet-filters-menu .bp6-menu-item .bp6-text-overflow-ellipsis", "Current");
    await closeMenu(page);
    await choose(page, '.model-list [data-facet="used"]', "Tiers");
    await page.until(`${shownModels}.join() === 'first-mini'`, "the model of a tier");
    await page.clickText(".fleet-filters-menu .bp6-menu-item .bp6-text-overflow-ellipsis", "Adaptive");
    await page.until(`${shownModels}.join() === 'first-mini,second-mini'`, "the models of a tier or of Adaptive");
    await closeMenu(page);
    await page.clickText(".model-list .fleet-filters .bp6-button", "Clear");
    await choose(page, '.model-list [data-facet="property"]', "Open weights");
    await page.until(`${shownModels}.join() === 'second-retired'`, "the model with open weights");
    await page.clickText(".fleet-filters-menu .bp6-menu-item .bp6-text-overflow-ellipsis", "Open weights");
    await page.clickText(".fleet-filters-menu .bp6-menu-item .bp6-text-overflow-ellipsis", "Known price");
    await page.until(`${shownModels}.join() === 'first-retired,first-mini,second-mini'`, "the models with a known price");
    await closeMenu(page);
    await page.clickText(".model-list .fleet-filters .bp6-button", "Clear");
    await page.until(`${shownModels}.length === 5`, "every model again");

    // A header sorts by its column, the other way at the second click; grouped, the sort orders the models of each provider.
    await page.click('.model-list th[data-column="context"] .fleet-table-sort');
    await page.until(`document.querySelector('.model-list th[data-column="context"]').getAttribute('aria-sort') === 'ascending'`, "the sort by context");
    assert.deepEqual(await page.evaluate(shownModels), ["first-old", "first-mini", "first-retired", "second-retired", "second-mini"]);
    await page.click('.model-list th[data-column="context"] .fleet-table-sort');
    await page.until(`document.querySelector('.model-list th[data-column="context"]').getAttribute('aria-sort') === 'descending'`, "the sort the other way");
    assert.deepEqual(await page.evaluate(shownModels), ["first-retired", "first-mini", "first-old", "second-mini", "second-retired"]);

    // One flat list: the Provider column comes, and the sort orders every model.
    await page.click(".model-list-group-toggle");
    await page.until(`${groups}.length === 0`, "the flat list");
    assert.deepEqual(await page.evaluate(`${headers}.slice(0, 2)`), ["model", "provider"]);
    assert.deepEqual(await page.evaluate(shownModels), ["second-mini", "first-retired", "second-retired", "first-mini", "first-old"]);
    await page.click('.model-list th[data-column="outputPrice"] .fleet-table-sort');
    await page.until(`${shownModels}.join() === 'first-mini,second-mini,first-retired,first-old,second-retired'`, "the sort by output price, the models without a price last");
    await page.click('.model-list th[data-column="provider"] .fleet-table-sort');
    await page.until(`${shownModels}.join() === 'first-retired,first-mini,first-old,second-retired,second-mini'`, "the sort by provider");

    // The columns are chosen, among them the release date and the knowledge cutoff.
    await page.click(".model-list-columns");
    await page.click('[data-model-column="release"]');
    await page.click('[data-model-column="knowledge"]');
    await page.click('[data-model-column="id"]');
    await page.until(`${headers}.join() === 'model,provider,context,output,inputPrice,outputPrice,reasoning,tools,image,release,knowledge'`, "the columns chosen");
    await closeMenu(page);
    assert.equal(await page.evaluate(`document.querySelector('.model-list tr[data-model="first-retired"] td[data-column="release"]').textContent`), "2026-05-22");
    await page.click('.model-list th[data-column="release"] .fleet-table-sort');
    await page.click('.model-list th[data-column="release"] .fleet-table-sort');
    await page.until(`${shownModels}.slice(0, 2).join() === 'first-mini,first-retired'`, "the latest release first");

    // What the list was made of is kept when the page opens again.
    await page.evaluate(`catalogFixture.remount()`);
    await listed(page);
    assert.deepEqual(await page.evaluate(groups), []);
    assert.deepEqual(await page.evaluate(headers), ["model", "provider", "context", "output", "inputPrice", "outputPrice", "reasoning", "tools", "image", "release", "knowledge"]);
    assert.equal(await page.evaluate(`document.querySelector('.model-list th[data-column="release"]').getAttribute('aria-sort')`), "descending");
    assert.deepEqual(await page.evaluate(`${shownModels}.slice(0, 2)`), ["first-mini", "first-retired"]);
    // A third click of the header gives the order of the providers back.
    await page.click('.model-list th[data-column="release"] .fleet-table-sort');
    await page.until(`${shownModels}.join() === 'first-retired,first-mini,first-old,second-retired,second-mini'`, "the order the providers report");
    await choose(page, '.model-list [data-facet="provider"]', "second");
    await closeMenu(page);
    await page.evaluate(`catalogFixture.remount()`);
    await page.until(`${shownModels}.join() === 'second-retired,second-mini'`, "the filter kept");
    assert.equal(await page.evaluate(total), "2 of 5");
  }, options);
});

test("the details of the selected model are beside the list, and say what uses it", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await listed(page);
    assert.equal(await page.evaluate(`document.querySelector('.model-details')`), null);
    await page.click('.model-list tr[data-model="first-mini"] td[data-column="context"]');
    await page.until(`document.querySelector('.model-details')?.getAttribute('aria-label') === 'Details for first-mini'`, "the details of the model");
    // Beside the table, which keeps its height and its rows in view.
    assert.deepEqual(await page.evaluate(`(() => { const frame = document.querySelector('.model-list .fleet-table-frame').getBoundingClientRect(), details = document.querySelector('.model-details').getBoundingClientRect(),
      row = document.querySelector('.model-list tr[data-model="first-mini"]').getBoundingClientRect(), main = document.querySelector('.models-settings');
      return [details.left >= frame.right, Math.abs(details.top - frame.top) < 2, Math.abs(details.bottom - frame.bottom) < 2, row.top >= frame.top && row.bottom <= frame.bottom, main.scrollHeight <= main.clientHeight]; })()`),
      [true, true, true, true, true]);
    assert.equal(await page.evaluate(`document.querySelector('.model-list tr[data-model="first-mini"]').getAttribute('aria-selected')`), "true");
    assert.equal(await page.evaluate(`document.querySelector('.model-details code').textContent`), "first / first-mini");
    assert.equal(await page.evaluate(`[...document.querySelectorAll('.model-details dt')].find(term => term.textContent === 'Release date').nextElementSibling.textContent`), "2026-10-01");
    assert.equal(await page.evaluate(`document.querySelector('.model-details .model-details-next').textContent.includes('Unavailable without an exact selected owned session.')`), true);
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.model-details-uses .bp6-button')].map(button => button.textContent)`), ["Complex tier", "Critic of Adaptive Medium"]);

    // The arrows move the selection, and the details follow.
    await page.evaluate(`document.querySelector('.model-list tr[data-model="first-mini"]').focus()`);
    await page.key("ArrowDown", 40);
    await page.until(`document.querySelector('.model-details')?.getAttribute('aria-label') === 'Details for first-old'`, "the details of the next model");
    assert.equal(await page.evaluate(`document.querySelector('.model-details-uses')`), null, "a model nothing uses");
    assert.equal(await page.evaluate(`document.querySelector('.model-details [role="status"]').textContent`), "Deprecated");

    // The choice of the model for the next Send of the selected session stays with the details of the model.
    await page.evaluate(`catalogFixture.selectSession()`);
    await page.click('.model-list tr[data-model="first-mini"] td[data-column="context"]');
    const use = `[...document.querySelectorAll('.model-details-next .bp6-button')].find(button => button.textContent === 'Use model for next Send')`;
    await page.until(`${use} && !${use}.disabled`, "the model offered for the next Send of the session");
    assert.equal(await page.evaluate(`document.querySelector('.model-details-next code').textContent`), "session-1");
    // The effort the select shows is the one applied, also when it was not touched: the one the model starts with.
    const shownEffort = `(() => { const select = document.querySelector('.model-details-next select'); return [select.value, select.selectedOptions[0].textContent]; })()`;
    assert.deepEqual(await page.evaluate(shownEffort), ["Low", "Low"]);
    await page.clickText(".model-details-next .bp6-button", "Use model for next Send");
    await page.until(`catalogFixture.applied.length === 1`, "the model chosen with its starting effort");
    assert.deepEqual(await page.evaluate(`catalogFixture.applied[0]`), { epoch: "epoch", sessionId: "session-1", providerKey: "first", modelId: "first-mini", reasoningEffort: "Low" });
    await page.evaluate(`(() => { const select = document.querySelector('.model-details-next select');
      Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, 'value').set.call(select, 'High');
      select.dispatchEvent(new Event('change', { bubbles: true })); })()`);
    await page.until(`document.querySelector('.model-details-next select').value === 'High'`, "the effort chosen");
    await page.clickText(".model-details-next .bp6-button", "Use model for next Send");
    await page.until(`catalogFixture.applied.length === 2`, "the model chosen for the next Send");
    assert.deepEqual(await page.evaluate(`catalogFixture.applied[1]`), { epoch: "epoch", sessionId: "session-1", providerKey: "first", modelId: "first-mini", reasoningEffort: "High" });
    // Another model starts with its own effort, which is not the first of its list.
    await page.click('.model-list tr[data-model="first-retired"] td[data-column="context"]');
    await page.until(`document.querySelector('.model-details')?.getAttribute('aria-label') === 'Details for first-retired' && document.querySelector('.model-details-next select')`, "the model the session runs on");
    assert.deepEqual(await page.evaluate(shownEffort), ["High", "High"]);
    await page.clickText(".model-details-next .bp6-button", "Use model for next Send");
    await page.until(`catalogFixture.applied.length === 3`, "the model chosen with the effort shown");
    assert.deepEqual(await page.evaluate(`[catalogFixture.applied[2].modelId, catalogFixture.applied[2].reasoningEffort]`), ["first-retired", "High"]);
    // A model of another provider than the session's is not offered.
    await page.click('.model-list tr[data-model="second-mini"] td[data-column="context"]');
    await page.until(`document.querySelector('.model-details')?.getAttribute('aria-label') === 'Details for second-mini' && ${use}?.disabled === true`, "a model of another provider, not offered");
    assert.equal(await page.evaluate(`document.querySelector('.model-details-next').textContent.includes("This provider is not the selected session's provider.")`), true);
    assert.equal(await page.evaluate(`catalogFixture.applied.length`), 3);

    // In a narrow window the details go under the list.
    await page.resize(700, 900);
    await page.until(`(() => { const frame = document.querySelector('.model-list .fleet-table-frame').getBoundingClientRect(), details = document.querySelector('.model-details').getBoundingClientRect();
      return details.top >= frame.bottom && frame.height > 100 && details.bottom <= innerHeight; })()`, "the details under the list");
    await page.resize(1600, 1000, 1.5);

    // What uses a model opens its tab; the cross closes the details.
    await page.click('.model-list tr[data-model="second-mini"] td[data-column="context"]');
    await page.until(`document.querySelector('.model-details-uses .bp6-button')?.textContent === 'Adaptive Medium'`, "the level that runs on the model");
    await page.click('.model-details [aria-label="Close details"]');
    await page.until(`!document.querySelector('.model-details')`, "the details closed");
    assert.equal(await page.evaluate(`document.querySelector('.model-list-split').hasAttribute('data-details')`), false);
    await page.click('.model-list tr[data-model="first-mini"] td[data-column="context"]');
    await page.clickText(".model-details-uses .bp6-button", "Complex tier");
    await page.until(`${tab} === 'tiers' && document.querySelector('.models-panel .model-tier-settings')`, "the Tiers tab from the details");
    await page.evaluate(`catalogFixture.open('models')`);
    await listed(page);
    await page.click('.model-list tr[data-model="first-mini"] td[data-column="context"]');
    await page.clickText(".model-details-uses .bp6-button", "Critic of Adaptive Medium");
    await page.until(`${tab} === 'adaptive' && document.querySelector('.models-panel .adaptive-settings')`, "the Adaptive tab from the details");
  }, options);
});

test("Models refreshes one provider from the list, or all of them one after the other", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await listed(page);
    assert.deepEqual(await page.evaluate(`catalogFixture.probes`), [], "navigation only reads cached inventory");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.model-list [data-refresh-provider]')].map(button => button.dataset.refreshProvider)`), ["first", "second"]);
    await page.evaluate(`catalogFixture.listed = 'new'; catalogFixture.hold = true`);
    await page.click('.model-list [data-refresh-provider="first"]');
    await page.until(`catalogFixture.pending.length === 1`, "provider refresh");
    assert.equal(await page.evaluate(`[...document.querySelectorAll('.model-list [data-refresh-provider], .model-list-refresh')].every(button => button.disabled || button.classList.contains('bp6-disabled'))`), true,
      "no other refresh starts while one runs");
    assert.deepEqual(await page.evaluate(`catalogFixture.probes`), ["first"]);
    await page.evaluate(`catalogFixture.pending.shift()()`);
    await page.until(`${shownModels}.includes('first-new')`, "new model");
    assert.deepEqual(await page.evaluate(shownModels), ["first-new", "first-mini", "first-old", "second-retired", "second-mini"], "the retired model is replaced, the other inventory is retained");
    assert.equal(await page.evaluate(`catalogFixture.reads.filter(id => id === 'second').length`), 1, "another provider is not read again");
    await page.until(`document.querySelector('.model-list-notice[role="status"]')?.textContent === 'Models refreshed.'`, "the refresh said");

    // The menu of the toolbar refreshes a provider, also when the list is flat, or every enabled provider in turn.
    await page.click(".model-list-refresh");
    await page.until(`document.querySelector('[data-refresh="all"]')`, "the menu of the refresh");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('[data-refresh]')].map(item => item.dataset.refresh)`), ["all", "first", "second"], "a disabled provider is not offered");
    await page.click('[data-refresh="all"]');
    await page.until(`catalogFixture.pending.length === 1`, "the first provider of the run");
    assert.deepEqual(await page.evaluate(`catalogFixture.probes`), ["first", "first"], "one provider test at a time");
    await page.evaluate(`catalogFixture.pending.shift()()`);
    await page.until(`catalogFixture.pending.length === 1 && catalogFixture.probes.length === 3`, "the second provider of the run");
    assert.deepEqual(await page.evaluate(`catalogFixture.probes`), ["first", "first", "second"]);
    await page.evaluate(`catalogFixture.hold = false; catalogFixture.pending.shift()()`);
    await page.until(`${shownModels}.includes('second-new')`, "second provider refreshed");
    assert.deepEqual(await page.evaluate(shownModels), ["first-new", "first-mini", "first-old", "second-new", "second-mini"]);
    await page.until(`!document.querySelector('.model-list-refresh').disabled`, "the run ended");
    await page.resize(900, 650);
    assert.equal(await page.evaluate(`(() => { const bar = document.querySelector('.model-list .fleet-filters'); return bar.scrollWidth > bar.clientWidth; })()`), false);
  }, options);
});

test("Models reports failed and stale refreshes, allows retry and ignores completion after unmount", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await listed(page);
    for (const failure of [{ status: 'busy' }, { replyEpoch: 'other' }, { replyProvider: 'other' }, { reject: true }, { status: 'probe_failed' }]) {
      await page.evaluate(`Object.assign(catalogFixture, { status: 'ok', replyEpoch: 'epoch', replyProvider: null, reject: false }, ${JSON.stringify(failure)})`);
      const probes = await page.evaluate<number>(`catalogFixture.probes.length`);
      await page.click('.model-list [data-refresh-provider="first"]');
      await page.until(`catalogFixture.probes.length === ${probes + 1} && document.querySelector('.model-list-notice[role="alert"]')?.textContent.startsWith('first: ') && !document.querySelector('.model-list-refresh').disabled`, "refresh failure");
      assert.equal(await page.evaluate(`document.body.textContent.includes('private diagnostic')`), false);
      assert.equal(await page.evaluate(`catalogFixture.reads.length`), 2, "invalid refresh does not replace inventory");
    }
    // A provider that fails does not keep the next one of a run from being read; a busy host ends the run.
    await page.click(".model-list-refresh");
    await page.click('[data-refresh="all"]');
    await page.until(`catalogFixture.probes.slice(-2).join() === 'first,second' && document.querySelectorAll('.model-list-notice[role="alert"]').length === 2 && !document.querySelector('.model-list-refresh').disabled`, "both failures of the run");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.model-list-notice[role="alert"]')].map(notice => notice.textContent.split(':')[0])`), ["first", "second"]);
    await page.evaluate(`catalogFixture.status = 'busy'`);
    const before = await page.evaluate<number>(`catalogFixture.probes.length`);
    await page.click(".model-list-refresh");
    await page.click('[data-refresh="all"]');
    await page.until(`catalogFixture.probes.length === ${before + 1} && document.querySelectorAll('.model-list-notice[role="alert"]').length === 1 && !document.querySelector('.model-list-refresh').disabled`, "the run ended by a busy host");
    assert.equal(await page.evaluate(`catalogFixture.reads.length`), 2);

    await page.evaluate(`Object.assign(catalogFixture, { status: 'ok', replyEpoch: 'epoch', replyProvider: null, reject: false, hold: true })`);
    await page.click('.model-list [data-refresh-provider="first"]');
    await page.until(`catalogFixture.pending.length === 1`, "held refresh");
    await page.evaluate(`catalogFixture.unmount()`);
    await page.until(`!document.querySelector('.model-catalog-page')`, "unmounted page");
    await page.evaluate(`catalogFixture.pending.shift()()`);
    assert.equal(await page.evaluate(`catalogFixture.reads.length`), 2, "obsolete refresh does not read again");
  }, options);
});

test("a refresh after which a provider lists no model says why, and not that the models are refreshed", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await listed(page);
    // The provider answers its test, and then cannot list its models (signed out, unavailable).
    await page.evaluate(`catalogFixture.unlisted = 'first'`);
    await page.click('.model-list [data-refresh-provider="first"]');
    await page.until(`${shownModels}.join() === 'second-retired,second-mini' && !document.querySelector('.model-list-refresh').disabled`, "the models of the provider gone");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.model-list-notice')].map(notice => [notice.getAttribute('role'), notice.textContent])`),
      [["alert", "first: Model inventory unavailable (Unavailable)."]]);
    // In a run of every provider too: the other one is read, and nothing says that all is refreshed.
    await page.click(".model-list-refresh");
    await page.click('[data-refresh="all"]');
    await page.until(`catalogFixture.probes.join() === 'first,first,second' && !document.querySelector('.model-list-refresh').disabled`, "the run of every provider");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.model-list-notice')].map(notice => notice.getAttribute('role'))`), ["alert"]);
    // Once it lists its models again, the refresh says so.
    await page.evaluate(`catalogFixture.unlisted = null`);
    await page.click(".model-list-refresh");
    await page.click('[data-refresh="first"]');
    await page.until(`${shownModels}.length === 5 && document.querySelector('.model-list-notice')?.textContent === 'Models refreshed.'`, "the models listed again");
    assert.equal(await page.evaluate(`document.querySelectorAll('.model-list-notice').length`), 1);
  }, options);
});

test("many providers that list no model leave the table its place, and a long list is drawn a page at a time", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await listed(page);
    await page.evaluate(`catalogFixture.broken = 12; catalogFixture.extra = 450; catalogFixture.remount()`);
    await page.until(`document.querySelectorAll('.model-list-notice[role="alert"]').length === 12 && ${total} === '455 in all'`, "the providers that list nothing, and the long list");
    await page.resize(1200, 620);
    // What the providers say scrolls in its few lines; the table and the line under it stay in the tab.
    assert.deepEqual(await page.evaluate(`(() => { const notices = document.querySelector('.model-list-notices'), frame = document.querySelector('.model-list .fleet-table-frame').getBoundingClientRect(),
      row = document.querySelector('.model-list tr[data-model="first-retired"]').getBoundingClientRect(), footer = document.querySelector('.model-list-footer').getBoundingClientRect();
      return [notices.scrollHeight > notices.clientHeight, notices.clientHeight <= 90, frame.height >= 200, row.top >= frame.top && row.bottom <= frame.bottom, footer.bottom <= innerHeight]; })()`),
      [true, true, true, true, true]);
    await page.resize(1600, 1000, 1.5);

    // The list draws its first page, and says how to see the rest.
    const drawn = `document.querySelectorAll('.model-list tr[data-row-key]').length`;
    assert.equal(await page.evaluate(drawn), 200);
    assert.equal(await page.evaluate(`document.querySelector('.model-list .fleet-table-more').textContent.includes('200 of 455')`), true);
    // A selected model that a sort sends to the end keeps its details, and the list still draws one page.
    await page.click('.model-list tr[data-model="first-retired"] td[data-column="context"]');
    await page.until(`document.querySelector('.model-details')?.getAttribute('aria-label') === 'Details for first-retired'`, "the details of the first model");
    await page.click(".model-list-group-toggle");
    await page.click('.model-list th[data-column="model"] .fleet-table-sort');
    await page.click('.model-list th[data-column="model"] .fleet-table-sort');
    await page.until(`document.querySelector('.model-list th[data-column="model"]').getAttribute('aria-sort') === 'descending' && ${shownModels}[0] === 'second-retired'`, "the names from the last");
    assert.equal(await page.evaluate(drawn), 200, "one page, though the selected model is past it");
    assert.equal(await page.evaluate(`document.querySelector('.model-list tr[data-model="first-retired"]')`), null);
    assert.equal(await page.evaluate(`document.querySelector('.model-details').getAttribute('aria-label')`), "Details for first-retired");
    assert.equal(await page.evaluate(`[...document.querySelectorAll('.model-list tr[data-row-key]')].filter(row => row.tabIndex === 0).map(row => row.dataset.model).join()`), "second-retired",
      "the keyboard still enters the list, at its first row");
    await page.clickText(".model-list .fleet-table-more .bp6-button", "Show all");
    await page.until(`${drawn} === 455 && document.querySelector('.model-list tr[data-model="first-retired"]')?.getAttribute('aria-selected') === 'true'`, "every model, the selected one among them");
  }, options);
});

test("tiers the settings file writes wrong are repaired on the Tiers tab, and Adaptive says so instead of offering a change", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await listed(page);
    await page.evaluate(`catalogFixture.answerTiers('models.tiers.quick[0]: no model')`);
    const problem = `document.querySelector('.models-panel .model-tiers-problem')?.textContent`;
    // The host answers no tier and saves no Adaptive until the tiers are repaired: Adaptive offers nothing to change.
    await page.evaluate(`catalogFixture.open('adaptive')`);
    await page.until(`${tab} === 'adaptive' && ${problem}`, "Adaptive over tiers written wrong");
    assert.equal(await page.evaluate(problem), "The settings file writes the model tiers wrong. Repair them on the Tiers tab of Settings > Models.models.tiers.quick[0]: no model");
    assert.equal(await page.evaluate(`document.querySelector('.models-panel .adaptive-settings, .models-panel input, .models-panel button')`), null);
    // The Tiers tab says that they are shown as none, with what is wrong, and writes them again.
    await page.evaluate(`catalogFixture.open('tiers')`);
    await page.until(`${tab} === 'tiers' && document.querySelector('.models-panel .model-tier-settings') && ${problem}`, "the tiers written wrong");
    assert.equal(await page.evaluate(problem), "The settings file writes the model tiers wrong: they are shown as none, and a change here writes them again.models.tiers.quick[0]: no model");
    assert.equal(await page.evaluate(`document.querySelectorAll('.models-panel .model-tier-target').length`), 0);
    assert.equal(await page.evaluate(`!!document.querySelector('.models-panel [aria-label="Add a model to Quick"]')`), true);
    // Once they read again, both tabs are as before.
    await page.evaluate(`catalogFixture.answerTiers(null)`);
    await page.until(`!${problem} && document.querySelector('.models-panel section.model-tier[aria-label="Complex"] .model-tier-model strong')?.textContent === 'first-mini'`, "the tiers, repaired");
    await page.evaluate(`catalogFixture.open('adaptive')`);
    await page.until(`document.querySelector('.models-panel .adaptive-settings [data-level="medium"][data-set="true"]') && !${problem}`, "Adaptive again");
    assert.deepEqual(await page.evaluate(`catalogFixture.saved`), []);
  }, options);
});

test("the answer of a change of Adaptive does not take back a later change that still waits", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await listed(page);
    await page.evaluate(`catalogFixture.open('adaptive')`);
    const medium = (set: boolean) => `document.querySelector('.models-panel .adaptive-settings [data-level="medium"][data-set="${set}"]')`;
    await page.until(`${medium(true)}?.querySelector('.adaptive-critic')`, "Adaptive Medium with its critic");
    await page.evaluate(`catalogFixture.holdAdaptive = true`);
    // Two changes whose answers wait: the critic of Medium is removed, then Medium is cleared.
    await page.click('.models-panel .adaptive-critic-remove');
    await page.until(`catalogFixture.pendingAdaptive.length === 1 && !document.querySelector('.models-panel .adaptive-critic')`, "the first change, shown while it waits");
    await page.click('.models-panel [data-level="medium"] button[aria-label="Clear the level Medium"]');
    await page.until(`catalogFixture.pendingAdaptive.length === 2 && ${medium(false)}`, "the second change");
    // The first answers: it says Medium without its critic, which a change made now would save over the second one.
    await page.evaluate(`catalogFixture.pendingAdaptive.shift()()`);
    await page.evaluate(`new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))`);
    assert.equal(await page.evaluate(`!!${medium(false)}`), true, "Medium stays cleared while its change waits");
    await page.evaluate(`catalogFixture.holdAdaptive = false; catalogFixture.pendingAdaptive.shift()()`);
    await page.until(`document.querySelector('.models-panel .adaptive-missing')`, "Adaptive without a level, as the host holds it");
    assert.equal(await page.evaluate(`!!${medium(false)}`), true);
    assert.deepEqual(await page.evaluate(`catalogFixture.adaptiveAsked.map(asked => asked.levels.map(level => level.level + ':' + level.critics.length).join())`), ["medium:0", ""]);
    assert.deepEqual(page.problems, []);
  }, options);
});

test("the tiers and Adaptive are shown once their settings are read, never as if they were empty; a read that fails is tried again", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await listed(page);
    await page.evaluate(`catalogFixture.holdTiers()`);
    await page.until(`catalogFixture.tierReads.length > 0 && ${shownModels}.length === 5`, "the page over tiers that are not read");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.models-tabs [role="tab"]')].map(tab => tab.querySelector('.space-section-tab-status')?.textContent ?? null)`), ["5", null, null]);
    // A link opens Adaptive at once: nothing of it can be changed before the host said what it holds.
    await page.evaluate(`catalogFixture.open('adaptive')`);
    await page.until(`${tab} === 'adaptive' && document.querySelector('.models-panel [role="status"]')?.textContent === 'Loading…'`, "Adaptive, which waits");
    assert.equal(await page.evaluate(`document.querySelector('.models-panel .adaptive-settings, .models-panel input, .models-panel button')`), null);
    await page.evaluate(`catalogFixture.open('tiers')`);
    await page.until(`${tab} === 'tiers' && document.querySelector('.models-panel [role="status"]')?.textContent === 'Loading…'`, "the tiers, which wait");
    assert.equal(await page.evaluate(`document.querySelector('.models-panel .model-tier-settings, .models-panel input, .models-panel button')`), null);

    // The host does not answer: the tab says so instead of loading for ever, and offers to read again.
    const failure = `document.querySelector('.models-panel [role="alert"]')`;
    await page.evaluate(`catalogFixture.tierReads.splice(0).forEach(read => read(false))`);
    await page.until(`${failure}?.textContent.startsWith('The model tiers could not be read.')`, "the tiers that could not be read");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.models-panel button')].map(button => button.textContent)`), ["Try again"]);
    assert.equal(await page.evaluate(`document.querySelector('.models-panel .model-tier-settings, .models-panel input')`), null);
    await page.evaluate(`catalogFixture.open('adaptive')`);
    await page.until(`${tab} === 'adaptive' && ${failure}?.textContent.startsWith('The model tiers could not be read.')`, "Adaptive, which says the same");
    assert.equal(await page.evaluate(`document.querySelector('.models-panel .adaptive-settings, .models-panel input')`), null);
    // Trying again reads them again; the failure stays said, its button busy, until the host answers.
    const retrying = `!!document.querySelector('.models-panel [role="alert"] .bp6-button.bp6-loading')`;
    await page.clickText(".models-panel .bp6-button", "Try again");
    await page.until(`catalogFixture.tierReads.length === 1 && ${retrying}`, "the tiers read again");
    assert.equal(await page.evaluate(`document.querySelector('.models-panel .adaptive-settings, .models-panel input')`), null);
    await page.evaluate(`catalogFixture.tierReads.splice(0).forEach(read => read(false))`);
    await page.until(`${failure} && !${retrying}`, "a second failure, said again");
    // The tiers read again when their tab opens; while that fails too, the tab says it as Adaptive did.
    await page.evaluate(`catalogFixture.open('tiers')`);
    await page.until(`${tab} === 'tiers' && catalogFixture.tierReads.length === 1 && ${failure}?.textContent.startsWith('The model tiers could not be read.')`, "the failure on the Tiers tab");
    assert.equal(await page.evaluate(`document.querySelector('.models-panel .model-tier-settings, .models-panel input')`), null);
    await page.evaluate(`catalogFixture.tierReads.splice(0).forEach(read => read(false))`);
    await page.clickText(".models-panel .bp6-button", "Try again");
    await page.until(`catalogFixture.tierReads.length === 1`, "the tiers read a third time");
    await page.evaluate(`catalogFixture.tierReads.splice(0).forEach(read => read())`);
    await page.until(`document.querySelector('.models-panel section.model-tier[aria-label="Complex"] .model-tier-model strong')?.textContent === 'first-mini'`, "the tiers the host holds");
    await page.evaluate(`catalogFixture.open('adaptive')`);
    await page.until(`document.querySelector('.models-panel .adaptive-settings [data-level="medium"][data-set="true"]') && document.querySelector('.models-panel .adaptive-settings .bp6-switch input').checked`, "Adaptive as the host holds it");
    assert.deepEqual(await page.evaluate(`catalogFixture.saved`), [], "nothing was saved");

    // Tiers that were read, and that the host no longer confirms when their tab reads them again, are not offered to be
    // changed: another window may have changed them, and a save replaces them all.
    await page.evaluate(`catalogFixture.open('tiers')`);
    await page.until(`${tab} === 'tiers' && catalogFixture.tierReads.length === 1 && document.querySelector('.models-panel .model-tier-settings')`, "the tiers, read again by their tab");
    await page.evaluate(`catalogFixture.tierReads.splice(0).forEach(read => read(false))`);
    await page.until(`${failure} && !document.querySelector('.models-panel .model-tier-settings, .models-panel input')`, "the tiers the host no longer confirms");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.models-tabs [role="tab"]')].map(tab => tab.querySelector('.space-section-tab-status')?.textContent ?? null)`), ["5", null, null]);
    await page.clickText(".models-panel .bp6-button", "Try again");
    await page.until(`catalogFixture.tierReads.length === 1`, "the tiers read once more");
    await page.evaluate(`catalogFixture.tierReads.splice(0).forEach(read => read())`);
    await page.until(`document.querySelector('.models-panel section.model-tier[aria-label="Complex"] .model-tier-model strong')?.textContent === 'first-mini'`, "the tiers again");
  }, options);
});

test("the composer wraps custom tiers after three columns and shows their label and guidance", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await listed(page);
    await page.evaluate("catalogFixture.showTierPicker()");
    await page.click("#tier-picker");
    await page.until("document.querySelectorAll('.composer-tiers > .composer-tier').length === 5", "all five tiers");
    const rows = await page.evaluate(`[...document.querySelectorAll('.composer-tiers > .composer-tier')].map(button => [
      button.querySelector('.composer-tier-name').textContent, button.getBoundingClientRect().top
    ])`) as [string, number][];
    assert.deepEqual(rows.map(([label]) => label), ["Complex", "Standard", "Quick", "Code review", "local"]);
    assert.deepEqual(rows.map(([, top]) => top === rows[0][1]), [true, true, true, false, false]);
    assert.equal(rows[3][1], rows[4][1]);
    assert.match(await page.evaluate("document.querySelectorAll('.composer-tiers > .composer-tier')[3].title") as string, /Check for regressions\./);

    await page.clickText(".composer-tier-name", "Code review");
    await page.click("#tier-picker");
    await page.until("document.querySelector('.composer-tier[aria-pressed=true] .composer-tier-name')?.textContent === 'Code review'", "the selected custom tier");
    assert.deepEqual(page.problems, []);
  }, options);
});
