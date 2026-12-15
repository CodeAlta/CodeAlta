import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { openReviewPage } from "../review/reviewBrowserHarness";
import { testLimit } from "../testTime";

test("the artboard canvas opens Grid from Board and Focus and returns to the chosen artboard", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const page = await openReviewPage(new URL("./artboardCanvas.mount.tsx", import.meta.url), '!!document.querySelector(".stage-board")');
  try {
    const renderError = 'document.getElementById("root").dataset.renderError';
    const openGrid = async () => {
      await page.evaluate('document.getElementById("grid").click()');
      await page.until(`document.querySelectorAll(".stage-grid-card").length === 2 || Boolean(${renderError})`);
      assert.equal(await page.value(renderError), null);
    };

    await openGrid();
    await page.evaluate('document.querySelectorAll(".stage-grid-card")[1].click()');
    await page.until(`!!document.querySelector('.stage-board [data-artboard-id="specimen"][data-selected="true"]')`);

    await page.evaluate('document.getElementById("focus").click()');
    await page.until('!!document.querySelector(".stage-focused-frame")');
    await openGrid();
  } finally {
    await page.close();
  }
});
