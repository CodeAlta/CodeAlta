import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas } from "../statistics/browserHarness";
import { testLimit } from "../testTime";

const options = {
  entry: "../workItems/workItemSettings.mount.tsx",
  fixture: "workItemSettingsFixture",
  rpcFixture: "../demo-api.ts",
  width: 960,
  height: 700,
  styles: ["../workItems/workItems.css"],
} as const;

test("WorkItemSettings settles settings-files requests, hides project override when sharing global config, and shows rejected draft errors",
  { skip: !edge, timeout: testLimit(60_000) }, async () => {
    await withCanvas(async page => {
      await page.until(`document.querySelector('[data-setting="work_items.plans_folder.project"]') !== null`, "project plans folder row rendered");
      // Wait briefly and ensure requests settle (StrictMode runs effects twice, plus one update when projectState arrives; never a loop).
      await new Promise(resolve => setTimeout(resolve, 250));
      const settled = await page.evaluate<{ filesList: number; projectSettings: number }>(`workItemSettingsFixture.counts()`);
      assert.ok(settled.filesList >= 1 && settled.filesList <= 6, `expected filesApi.list to settle, got ${settled.filesList}`);
      assert.ok(settled.projectSettings >= 1 && settled.projectSettings <= 4, `expected projectSettings to settle, got ${settled.projectSettings}`);

      // A rejected server save displays its error message on the submitted draft until the user edits the input.
      await page.evaluate(`workItemSettingsFixture.setScenario({ epoch: "epoch-1", sharesGlobalConfig: false, rejectProjectSave: true })`);
      await page.until(`document.querySelector('[data-setting="work_items.plans_folder.project"] input') !== null`, "project input ready");
      await page.evaluate(`(() => {
        const input = document.querySelector('[data-setting="work_items.plans_folder.project"] input');
        const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
        setter.call(input, 'docs/plans');
        input.dispatchEvent(new Event('input', { bubbles: true }));
        input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
      })()`);
      await page.until(`document.querySelector('[data-setting="work_items.plans_folder.project"] [role="alert"]')?.textContent === 'Host rejected folder.'`, "server error visible on rejected draft");

      // Without an epoch, mounting also settles without looping.
      await page.evaluate(`workItemSettingsFixture.resetCounts(); workItemSettingsFixture.setScenario({ epoch: null, sharesGlobalConfig: false, rejectProjectSave: false })`);
      await new Promise(resolve => setTimeout(resolve, 200));
      const noEpoch = await page.evaluate<{ filesList: number }>(`workItemSettingsFixture.counts()`);
      assert.equal(noEpoch.filesList, 0, "filesApi.list is not called without an epoch");

      // When the project shares the global config file, the project override row is hidden.
      await page.evaluate(`workItemSettingsFixture.setScenario({ epoch: "epoch-1", sharesGlobalConfig: true, rejectProjectSave: false })`);
      await page.until(`document.querySelector('[data-setting="work_items.plans_folder.project"]') === null`, "project override row hidden when sharing global config");
    }, options);
  });
