import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas } from "./statistics/browserHarness";
import { testLimit } from "./testTime";

test("the desktop host receives saved provider favorites and subsequent changes", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`modelsFixture.favorites.length > 0 && document.querySelector('.provider-settings-favorite')`, "initial favorites");
    assert.deepEqual(await page.evaluate(`modelsFixture.favorites.at(-1)`), []);
    await page.click('[aria-label="Add second to favorites"]');
    await page.until(`modelsFixture.favorites.at(-1)?.[0] === "second"`, "favorite reported");
    await page.click('[aria-label="Remove second from favorites"]');
    await page.until(`modelsFixture.favorites.at(-1)?.length === 0`, "removal reported");
    assert.equal(await page.evaluate(`modelsFixture.calls.length`), 0);
  }, { entry: "../providerModels.mount.tsx", fixture: "modelsFixture", rpcFixture: "../demo-api.ts", width: 1600, height: 1000 });
});

test("provider default-model picker lists, searches and selects without saving and rejects obsolete reads", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector('#provider-model')`, "provider form");
    assert.equal(await page.evaluate(`modelsFixture.calls.length`), 0, "no provider is queried before opening its picker");
    await page.click('[aria-label="Choose a model"]');
    await page.until(`document.querySelector('[data-model-id="first-fast"]')`, "available provider models");
    await page.click('[aria-label="Search models"]');
    await page.type('reasoning');
    await page.until(`!document.querySelector('[data-model-id="first-fast"]')`, "filtered models");
    await page.key('ArrowDown', 40);
    await page.key('Enter', 13);
    await page.until(`document.querySelector('#provider-model').value === 'first-reasoning'`, "keyboard selection");
    assert.equal(await page.evaluate(`modelsFixture.saved.length`), 0, "choosing changes only the draft");
    // The picker keeps the focus during its closing transition: keys typed in the field before it is gone are lost (seen
    // on CI: 'first-reasoning-custo', and the field left as it was).
    await page.until(`!document.querySelector('.provider-model-picker')`, "closed picker");
    await page.click('#provider-model');
    await page.key('End', 35);
    await page.type('-custom');
    await page.until(`document.querySelector('#provider-model').value === 'first-reasoning-custom'`, "typed custom model");
    await page.click('#provider-model + .bp6-input-action button');
    assert.equal(await page.evaluate(`document.querySelector('#provider-model').value`), '', "reset preserves the provider default");
    await page.evaluate(`modelsFixture.hold = true`);
    await page.click('[aria-label="Choose a model"]');
    await page.until(`modelsFixture.pending.length === 1`, "held inventory read");
    await page.key('Escape', 27);
    await page.click('[data-provider-key="second"]');
    await page.evaluate(`modelsFixture.hold = false; modelsFixture.pending.shift()()`);
    await page.click('[aria-label="Choose a model"]');
    await page.until(`document.querySelector('[data-model-id="second-fast"]')`, "second provider models");
    assert.equal(await page.evaluate(`!!document.querySelector('[data-model-id="first-fast"]')`), false);
    await page.click('[aria-label="Search models"]');
    await page.key('Escape', 27);
    await page.until(`!document.querySelector('.provider-model-picker')`, "closed picker");
    await page.evaluate(`modelsFixture.status = 'unavailable'`);
    await page.click('[aria-label="Choose a model"]');
    await page.until(`document.querySelector('.provider-model-picker [role="alert"]')`, "inventory error");
    await page.evaluate(`modelsFixture.status = 'ok'`);
    await page.clickText('.provider-model-picker button', 'Try again');
    await page.until(`document.querySelector('[data-model-id="second-fast"]')`, "retry");
    await page.click('[data-model-id="second-fast"]');
    await page.clickText('.provider-settings-footer button', 'Save and apply');
    await page.until(`modelsFixture.saved.length === 1`, "explicit save");
    assert.equal(await page.evaluate(`modelsFixture.saved[0].provider.model`), 'second-fast');
  }, { entry: "../providerModels.mount.tsx", fixture: "modelsFixture", rpcFixture: "../demo-api.ts", width: 1600, height: 1000, ratio: 1.5 });
});

test("a default model the provider's complete inventory does not list is named above its models", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    const missing = `document.querySelector('.provider-model-picker .provider-model-missing')?.textContent ?? null`;
    const reopen = async () => {
      await page.click('[aria-label="Choose a model"]');
      await page.until(`document.querySelector('.provider-model-picker [data-model-id]')`, "the models of the provider");
    };
    const close = async () => {
      await page.click('[aria-label="Search models"]');
      await page.key('Escape', 27);
      await page.until(`!document.querySelector('.provider-model-picker')`, "closed picker");
    };
    await page.until(`document.querySelector('#provider-model')`, "provider form");
    assert.equal(await page.evaluate(`document.querySelector('#provider-model').placeholder`), "first-retired", "the field is left to the default of the template");
    await reopen();
    assert.equal(await page.evaluate(missing), "This provider does not list first-retired. Choose one of its models.");
    // A model of the list is chosen: nothing is missing any more, and nothing is saved.
    await page.click('[aria-label="Search models"]');
    await page.key('ArrowDown', 40);
    await page.key('Enter', 13);
    await page.until(`document.querySelector('#provider-model').value === 'first-fast'`, "the chosen model");
    await reopen();
    assert.equal(await page.evaluate(missing), null);
    await close();
    // A model typed by hand that the list does not have is named as well.
    await page.click('#provider-model');
    await page.key('End', 35);
    await page.type('-custom');
    await reopen();
    assert.equal(await page.evaluate(missing), "This provider does not list first-fast-custom. Choose one of its models.");
    await close();
    // A bounded inventory may leave a model out: nothing is said of it.
    await page.evaluate(`modelsFixture.truncated = true`);
    await reopen();
    assert.equal(await page.evaluate(missing), null);
    await close();
    // A provider whose default is the first model listed has nothing missing.
    await page.evaluate(`modelsFixture.truncated = false`);
    await page.click('[data-provider-key="second"]');
    await reopen();
    assert.equal(await page.evaluate(missing), null);
    assert.equal(await page.evaluate(`modelsFixture.saved.length`), 0, "looking saves nothing");
  }, { entry: "../providerModels.mount.tsx", fixture: "modelsFixture", rpcFixture: "../demo-api.ts" });
});

test("provider model inventories reject foreign replies and explain empty or bounded lists", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector('#provider-model')`, "provider form");
    for (const [change, message] of [
      [{ replyEpoch: 'other' }, 'Host identity changed. Reload required.'],
      [{ replyEpoch: 'epoch', replyProvider: 'other' }, 'Invalid model inventory. Reload required.'],
      [{ replyProvider: null, empty: true }, 'This provider reported no models. A configured default is not inventory.'],
      [{ empty: false, truncated: true }, 'Some provider inventories are bounded; more models may exist.'],
    ] as const) {
      await page.evaluate(`Object.assign(modelsFixture, ${JSON.stringify(change)})`);
      await page.click('[aria-label="Choose a model"]');
      await page.until(`document.querySelector('.provider-model-picker')?.textContent.includes(${JSON.stringify(message)})`, message);
      await page.click('[aria-label="Search models"]');
      await page.key('Escape', 27);
      await page.until(`!document.querySelector('.provider-model-picker')`, "closed picker");
    }
    await page.click('#provider-url');
    await page.key('End', 35);
    await page.type('/changed');
    assert.equal(await page.evaluate(`document.querySelector('[aria-label="Choose a model"]').disabled`), true, "unsaved connection changes cannot query the old provider");
    assert.equal(await page.evaluate(`document.querySelector('#provider-model').disabled`), false, "manual model IDs remain editable");
  }, { entry: "../providerModels.mount.tsx", fixture: "modelsFixture", rpcFixture: "../demo-api.ts" });
});

test("a provider that lists hundreds of models offers all of them", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    // Azure OpenAI lists 475 models in one page: the ones after the 128th were once refused as an invalid inventory.
    await page.until(`document.querySelector('#provider-model')`, "provider form");
    await page.evaluate(`modelsFixture.listed = 473`);
    await page.click('[aria-label="Choose a model"]');
    await page.until(`document.querySelector('[data-model-id="first-listed-472"]')`, "the last model of a large inventory");
    assert.equal(await page.evaluate(`document.querySelectorAll('.provider-model-picker [data-model-id]').length`), 475);
    await page.click('[aria-label="Search models"]');
    await page.type('listed-422');
    await page.until(`document.querySelectorAll('.provider-model-picker [data-model-id]').length === 1`, "the searched model");
    await page.click('[data-model-id="first-listed-422"]');
    await page.until(`document.querySelector('#provider-model').value === 'first-listed-422'`, "a model listed after the 128th");
  }, { entry: "../providerModels.mount.tsx", fixture: "modelsFixture", rpcFixture: "../demo-api.ts" });
});

test("switching provider models shows only the new model's sizes, does not borrow for unlisted IDs, and lets users clear an inapplicable saved size", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    const options = `Array.from(document.querySelectorAll('#provider-context-size option')).map(o => o.value)`;
    await page.until(`document.querySelector('[data-provider-key="sized"]')`, "sized provider");
    await page.click('[data-provider-key="sized"]');
    await page.until(`document.querySelector('#provider-context-size')?.value === '1000000'`, "initial 1M selection");
    assert.deepEqual(await page.evaluate(options), ["", "200000", "1000000"]);

    // Switch to a model with different (and unordered/duplicate) sizes: shows Default, sorted unique options, and Clear saved size.
    await page.click('[aria-label="Choose a model"]');
    await page.until(`document.querySelector('[data-model-id="sized-gpt"]')`, "GPT model");
    await page.click('[data-model-id="sized-gpt"]');
    await page.until(`document.querySelector('#provider-context-size')?.value === ''`, "fallback to Default");
    assert.deepEqual(await page.evaluate(options), ["", "272000", "1100000"]);
    await page.until(`document.querySelector('.provider-context-size-saved')?.textContent.includes('1M')`, "clear-saved notice on GPT");

    // Unlisted custom ID: must NOT borrow sized-opus's [200k, 1M]; only shows the saved 1M for clearing.
    await page.until(`!document.querySelector('.provider-model-picker')`, "closed picker");
    await page.click('#provider-model');
    await page.key('End', 35);
    await page.type('-unlisted');
    await page.until(`document.querySelector('#provider-model').value === 'sized-gpt-unlisted'`, "unlisted model ID");
    assert.deepEqual(await page.evaluate(options), ["", "1000000"]);

    // Switch to a model with no selectable sizes: menu disappears, Clear saved size stays available and saves contextSize: null.
    await page.click('[aria-label="Choose a model"]');
    await page.until(`document.querySelector('[data-model-id="sized-plain"]')`, "Plain model");
    await page.click('[data-model-id="sized-plain"]');
    await page.until(`!document.querySelector('#provider-context-size')`, "menu hidden for model with no sizes");
    await page.until(`document.querySelector('.provider-context-size-saved button')`, "Clear saved size button");
    await page.click('.provider-context-size-saved button');
    await page.until(`!document.querySelector('.provider-context-size-saved')`, "cleared saved notice");
    await page.clickText('.provider-settings-footer button', 'Save and apply');
    await page.until(`modelsFixture.saved.length === 1`, "saved provider");
    assert.equal(await page.evaluate(`modelsFixture.saved[0].provider.model`), 'sized-plain');
    assert.equal(await page.evaluate(`modelsFixture.saved[0].provider.contextSize`), null);
  }, { entry: "../providerModels.mount.tsx", fixture: "modelsFixture", rpcFixture: "../demo-api.ts" });
});
