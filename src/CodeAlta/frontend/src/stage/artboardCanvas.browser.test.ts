import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { openReviewPage } from "../review/reviewBrowserHarness";
import { testLimit } from "../testTime";

test("the artboard canvas opens Grid from Board and Focus and returns to the chosen artboard", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const renderError = 'document.getElementById("root").dataset.renderError';
  const page = await openReviewPage(new URL("./artboardCanvas.mount.tsx", import.meta.url), `!!document.querySelector(".stage-board") || ${renderError}`);
  try {
    const untilRendered = async (condition: string) => {
      await page.until(`(${condition}) || ${renderError}`);
      assert.equal(await page.value(renderError), null);
    };
    const openGrid = async () => {
      await page.evaluate('document.getElementById("grid").click()');
      await untilRendered('document.querySelectorAll(".stage-grid-card").length === 3');
    };

    assert.equal(await page.value(renderError), null);
    await openGrid();
    await page.evaluate('document.querySelectorAll(".stage-grid-card")[1].click()');
    const selected = 'document.querySelector(".stage-board [data-selected]")?.dataset.artboardId';
    await untilRendered(`${selected} === "specimen"`);

    // A sibling frame finishing its handshake after the switch must not steal the Grid selection.
    await page.evaluate(`{
      const frame = document.querySelector('[data-artboard-id="buttons"] iframe');
      const channel = new MessageChannel();
      channel.port1.onmessage = e => { if (e.data.result) frame.dataset.connected = "true"; };
      window.dispatchEvent(new MessageEvent("message", {
        source: frame.contentWindow, origin: "data:text/html,", ports: [channel.port2],
        data: { jsonrpc: "2.0", method: "artifact/initialize", id: 0, params: { bridgeVersion: "1.0", path: "Buttons" } },
      }));
    }`);
    await untilRendered('!!document.querySelector("iframe[data-connected]")');
    await page.frames();
    assert.equal(await page.value(selected), "specimen");

    // A view change can interrupt a marquee. Releasing in Focus must not clear the selection.
    await page.evaluate('document.querySelector(".stage-board").dispatchEvent(new PointerEvent("pointerdown", { bubbles: true }))');
    await page.evaluate('document.getElementById("focus").click()');
    await untilRendered('!!document.querySelector(".stage-focused-frame")');
    assert.equal(await page.value('document.querySelector(".stage-focused-frame").src'), "data:text/html,Specimen");
    await page.evaluate('window.dispatchEvent(new PointerEvent("pointerup"))');
    await openGrid();
    assert.equal(await page.value('document.querySelector(".stage-grid-card[data-selected] strong")?.textContent'), "Specimen");
    assert.deepEqual(page.errors, []);
  } finally {
    await page.close();
  }
});
