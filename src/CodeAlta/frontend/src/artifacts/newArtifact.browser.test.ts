import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { openReviewPage } from "../review/reviewBrowserHarness";
import { testLimit } from "../testTime";

test("NewArtifactDialog switches types and creates an artifact with the matching sessionKind without a duplicate prompt box", { skip: !browserExecutable, timeout: testLimit(60_000) }, async () => {
  const page = await openReviewPage(new URL("./newArtifact.mount.tsx", import.meta.url), `document.querySelectorAll(".new-artifact-type-pill").length === 3`,
    new URL("./newArtifact.neoastra.mount.ts", import.meta.url));
  try {
    assert.equal(await page.value(`!!document.querySelector(".new-artifact-prompt-input")`), false, "Prompt box is written in the opened session composer instead.");
    assert.equal(await page.value(`!!document.querySelector(".new-artifact-agent-chip")`), false, "Model/provider/prompt are chosen in the opened session composer instead.");

    // Selecting Design System must fit the Starting point control without vertical scrolling by default.
    await page.evaluate(`document.querySelectorAll(".new-artifact-type-pill")[1].click()`);
    await page.until(`!!document.querySelector('select[id$="-ds-starter"]')`);
    const dsScroll = await page.value<{ scrollHeight: number; clientHeight: number }>(
      `(() => { const b = document.querySelector(".new-artifact-body"); return { scrollHeight: b.scrollHeight, clientHeight: b.clientHeight }; })()`
    );
    assert.ok(dsScroll.scrollHeight <= dsScroll.clientHeight, `Design System dialog should not scroll by default (scrollHeight=${dsScroll.scrollHeight}, clientHeight=${dsScroll.clientHeight})`);

    await page.evaluate(`document.querySelectorAll(".new-artifact-type-pill")[2].click()`);
    await page.until(`document.querySelector(".new-artifact-type-summary")?.textContent.includes("board")`);
    await page.evaluate(`document.querySelector(".new-artifact-footer-actions button:last-child").click()`);
    await page.until("!!window.artifactDraft.result");
    assert.deepEqual(await page.value("[window.artifactDraft.result.sessionKind, window.artifactDraft.result.type.id]"),
      ["artifact/acme.board", "acme.board"]);
    assert.deepEqual(page.errors, []);
  } finally { await page.close(); }
});
