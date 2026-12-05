import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas } from "../statistics/browserHarness";
import { testLimit } from "../testTime";

const options = { entry: "../pluginProviders/providerCatalog.mount.tsx", fixture: "catalogFixture", rpcFixture: "../demo-api.ts", width: 1100, height: 800 } as const;

// The window of the app opens no page of the web itself: the link of an agent goes to the host, which opens its browser.
test("the link of an agent of the catalog is opened by the host, not by the window", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`!!document.querySelector('.provider-catalog-link')`, "the card of the agent with its link");
    const before = await page.evaluate<string>("location.href");
    await page.evaluate(`document.querySelector('.provider-catalog-link').click()`);
    await page.until(`window.catalogFixture.opened.length === 1`, "the link handed to the host");
    assert.deepEqual(await page.evaluate<string[]>("window.catalogFixture.opened"), ["https://cursor.com/cli"]);
    assert.equal(await page.evaluate<string>("location.href"), before, "the page did not follow the link");
  }, options);
});

test("an already-added catalog entry offers Add another and tracks the new count and key", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    const card = `[data-entry="antigravity-acp"]`;
    await page.until(`!!document.querySelector('${card}')`, "the already-added Antigravity card");
    await page.clickText(`${card} button`, "Add another");
    await page.until(`window.catalogFixture.addedKeys.length === 1`, "second instance added");
    assert.deepEqual(await page.evaluate<string[]>("window.catalogFixture.addedKeys"), ["antigravity-acp-2"]);
    assert.match(String(await page.evaluate(`document.querySelector('${card}').textContent`)), /2 added/);
    await page.clickText(`${card} button`, "Open");
    await page.until(`window.catalogFixture.openedProviderKeys.length === 1`, "opened the new provider");
    assert.deepEqual(await page.evaluate<string[]>("window.catalogFixture.openedProviderKeys"), ["antigravity-acp-2"]);
  }, options);
});
