import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas } from "../statistics/browserHarness";
import { testLimit } from "../testTime";

const options = { entry: "../pluginProviders/providerUpdateComposer.mount.tsx", fixture: "providerUpdateFixture", rpcFixture: "../pluginProviders/providerUpdateComposer.neoastra.mount.ts", width: 1200, height: 900, reducedMotion: true } as const;

test("composer chip and card surface a provider update, show progress without layout shift, then probe and populate models", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector('.composer-selection-update')?.getAttribute('title') === 'Update to 1.4.0'`, "update indicator on collapsed chip");
    await page.click('.composer-selection');
    await page.until(`document.querySelector('.composer-provider-update-button')?.getAttribute('title') === 'Update to 1.4.0'`, "update button beside provider dropdown");
    // Wait for the popover entrance transition to settle so bounds compare layout, not animation frames.
    await page.until(`(() => { const p = document.querySelector('#composer-provider-test'); return p && Math.abs(p.getBoundingClientRect().height - 30) < 0.01 && document.querySelector('.composer-selection-popover')?.getAnimations({ subtree: true }).every(a => a.playState !== 'running'); })()`, "popover transition to settle");

    const rectOf = (selector: string) => page.evaluate<{ top: number; left: number; width: number; height: number }>(
      `(() => { const r = document.querySelector(${JSON.stringify(selector)}).getBoundingClientRect(); return { top: r.top, left: r.left, width: r.width, height: r.height }; })()`,
    );
    const chipBefore = await rectOf('.composer-selection');
    const chipBadgeBefore = await rectOf('.composer-selection-update');
    const providerBefore = await rectOf('#composer-provider-test');
    const modelBefore = await rectOf('#composer-model-test');
    const buttonBefore = await rectOf('.composer-provider-update-button');
    assert.ok(buttonBefore.left >= providerBefore.left + providerBefore.width - 1, "update button sits right next to the provider dropdown");

    // Failed attempt shows an alert, keeps the button enabled for retry, and clears the error on retry.
    await page.evaluate(`providerUpdateFixture.failNext = true`);
    await page.click('.composer-provider-update-button');
    await page.until(`providerUpdateFixture.updateCalls === 1 && document.querySelector('.composer-selection-notice[role="alert"]')?.textContent?.includes('network reset')`, "error alert after failed update");
    assert.equal(await page.evaluate(`document.querySelector('.composer-provider-update-button')?.hasAttribute('disabled')`), false, "button re-enables for retry after failure");

    await page.evaluate("document.querySelector('.composer-provider-update-button').focus()");
    await page.key("Enter", 13);
    await page.until(`providerUpdateFixture.updateCalls === 2 && !!document.querySelector('.composer-provider-update-progress')`, "thin progress bar under provider dropdown");
    assert.equal(await page.evaluate(`document.querySelector('.composer-selection-notice[role="alert"]')`), null, "previous error clears on retry");

    assert.equal(await page.evaluate("document.activeElement?.id"), "composer-provider-test", "keyboard focus stays in the card");
    assert.match(String(await page.evaluate("document.querySelector('.composer-provider-update-progress [role=progressbar]')?.getAttribute('aria-label')")), /Downloading/);
    const chipDuring = await rectOf('.composer-selection');
    const chipBadgeDuring = await rectOf('.composer-selection-update');
    const providerDuring = await rectOf('#composer-provider-test');
    const modelDuring = await rectOf('#composer-model-test');
    const progressDuring = await rectOf('.composer-provider-update-progress');
    assert.equal(chipDuring.width, chipBefore.width, "collapsed chip does not shift width when download icon turns to spinner");
    assert.equal(chipBadgeDuring.width, chipBadgeBefore.width, "chip update badge keeps fixed width for icon and spinner");
    assert.deepEqual(providerDuring, providerBefore, "provider dropdown does not shift during update");
    assert.deepEqual(modelDuring, modelBefore, "model dropdown does not shift during update");
    assert.equal(progressDuring.height, 2, `progress line must be thin, got ${progressDuring.height}px`);
    assert.ok(progressDuring.top >= providerDuring.top + providerDuring.height, "progress line sits below the provider dropdown");

    await page.evaluate(`providerUpdateFixture.finishProgress.resolve()`);
    await page.evaluate(`providerUpdateFixture.finishUpdate.resolve()`);
    await page.until(`providerUpdateFixture.revalidateCalls === 1 && document.querySelector('#composer-model-test')?.getAttribute('data-probing') === 'true'`, "model dropdown turns to Probing…");
    assert.match(String(await page.evaluate(`document.querySelector('#composer-model-test').textContent`)), /Probing…/);
    assert.ok(await page.evaluate(`!!document.querySelector('#composer-model-test .activity-spinner')`), "spinner sits next to Probing…");
    assert.equal(await page.evaluate(`document.querySelector('.composer-provider-update-button')`), null, "update button disappears after update completes");

    await page.evaluate(`providerUpdateFixture.finishProbe.resolve()`);
    await page.until(`document.querySelector('#composer-model-test')?.textContent?.includes('Gemini New') && !document.querySelector('#composer-model-test')?.getAttribute('data-probing')`, "model dropdown populates after probe");
    assert.equal(await page.evaluate(`document.querySelector('.composer-selection-update')`), null, "update badge clears on collapsed chip");
  }, options);
});

test("a probe supersedes an earlier manual refresh without leaving its spinner running", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until("!!document.querySelector('.composer-selection-update')", "offered update");
    await page.click(".composer-selection");
    await page.evaluate("providerUpdateFixture.catalog.holdRefresh = true");
    await page.click("#composer-model-test");
    await page.until("providerUpdateFixture.catalog.refreshing", "model list refresh started");
    // A second surface starts the update while the picker still has its refresh in flight.
    await page.evaluate("providerUpdateFixture.setSettings(true)");
    await page.until("!!document.querySelector('.plugin-provider-command button')", "Settings update button");
    await page.evaluate("document.querySelector('.plugin-provider-command button').click()");
    await page.evaluate("providerUpdateFixture.finishProgress.resolve(); providerUpdateFixture.finishUpdate.resolve(); providerUpdateFixture.finishProbe.resolve()");
    await page.until("document.querySelector('#composer-model-test')?.textContent.includes('Gemini New')", "reloaded draft models");
    await page.evaluate("providerUpdateFixture.catalog.releaseRefresh(); new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))");
    assert.equal(await page.evaluate("providerUpdateFixture.catalog.refreshing"), false);
  }, options);
});

test("Settings can close during an update and the composer stays disabled until its models arrive", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.evaluate("document.documentElement.classList.remove('bp6-dark'); providerUpdateFixture.holdModels = true; providerUpdateFixture.setSettings(true)");
    await page.until("!!document.querySelector('.plugin-provider-command button')", "Settings update button");
    await page.click(".plugin-provider-command button");
    await page.until("document.querySelector('.composer-selection-update')?.dataset.phase === 'updating'", "shared download");
    await page.evaluate("providerUpdateFixture.setSettings(false)");
    await page.click(".composer-selection");
    await page.until("!!document.querySelector('.composer-provider-update-button:disabled')", "no second update while downloading");
    await page.evaluate("providerUpdateFixture.finishProgress.resolve(); providerUpdateFixture.finishUpdate.resolve(); providerUpdateFixture.finishProbe.resolve()");
    await page.until("providerUpdateFixture.modelReads === 1", "composer starts reloading models");
    assert.equal(await page.evaluate("document.querySelector('#composer-model-test').disabled"), true);
    await page.evaluate("providerUpdateFixture.finishModels.resolve()");
    await page.until("document.querySelector('#composer-model-test')?.textContent.includes('Gemini New')", "new models");
    assert.equal(await page.evaluate("providerUpdateFixture.updateCalls"), 1);
  }, options);
});

test("a late Settings read cannot restore the old command or offer a completed update again", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.evaluate("providerUpdateFixture.holdDetails = true; providerUpdateFixture.setSettings(true)");
    await page.until("providerUpdateFixture.detailReads > 0 && !!document.querySelector('.composer-selection-update')", "pending Settings read");
    await page.click(".composer-selection");
    await page.click(".composer-provider-update-button");
    await page.evaluate("providerUpdateFixture.finishProgress.resolve(); providerUpdateFixture.finishUpdate.resolve(); providerUpdateFixture.finishProbe.resolve()");
    const command = "document.querySelector('.plugin-provider-command code')?.textContent";
    await page.until(command + " === 'agy-new'", "refreshed command");
    await page.evaluate("providerUpdateFixture.finishDetails.resolve(); new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))");
    assert.equal(await page.evaluate(command), "agy-new");
    assert.equal(await page.evaluate("document.querySelectorAll('.composer-selection-update, .plugin-provider-command button').length"), 0);
    assert.equal(await page.evaluate("providerUpdateFixture.changed"), 1);
  }, options);
});

test("an update finishing on the previous host does not refresh the new host's composer", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until("!!document.querySelector('.composer-selection-update')", "offered update");
    await page.click(".composer-selection");
    await page.click(".composer-provider-update-button");
    await page.until("providerUpdateFixture.updateCalls === 1", "download started");
    await page.evaluate("providerUpdateFixture.setEpoch('next')");
    await page.until("document.querySelector('.composer-selection-update')?.dataset.phase === 'idle'", "new host");
    await page.evaluate("providerUpdateFixture.finishProgress.resolve(); providerUpdateFixture.finishUpdate.resolve(); providerUpdateFixture.finishProbe.resolve()");
    await page.until("providerUpdateFixture.probed", "old host probe");
    assert.equal(await page.evaluate("providerUpdateFixture.modelReads"), 0);
  }, options);
});
