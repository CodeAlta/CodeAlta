import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas } from "../statistics/browserHarness";
import { testLimit } from "../testTime";

const options = { entry: "../pluginProviders/providerUpdateComposer.mount.tsx", fixture: "providerUpdateFixture", rpcFixture: "../demo-api.ts", width: 1200, height: 900, reducedMotion: true } as const;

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

    await page.click('.composer-provider-update-button');
    await page.until(`providerUpdateFixture.updateCalls === 2 && !!document.querySelector('.composer-provider-update-progress')`, "thin progress bar under provider dropdown");
    assert.equal(await page.evaluate(`document.querySelector('.composer-selection-notice[role="alert"]')`), null, "previous error clears on retry");

    const chipDuring = await rectOf('.composer-selection');
    const chipBadgeDuring = await rectOf('.composer-selection-update');
    const providerDuring = await rectOf('#composer-provider-test');
    const modelDuring = await rectOf('#composer-model-test');
    const progressDuring = await rectOf('.composer-provider-update-progress');
    assert.equal(chipDuring.width, chipBefore.width, "collapsed chip does not shift width when download icon turns to spinner");
    assert.equal(chipBadgeDuring.width, chipBadgeBefore.width, "chip update badge keeps fixed width for icon and spinner");
    assert.deepEqual(providerDuring, providerBefore, "provider dropdown does not shift during update");
    assert.deepEqual(modelDuring, modelBefore, "model dropdown does not shift during update");
    assert.ok(progressDuring.height <= 4, `progress line must be thin, got ${progressDuring.height}px`);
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
