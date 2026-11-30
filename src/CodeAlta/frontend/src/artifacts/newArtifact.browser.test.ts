import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { openReviewPage } from "../review/reviewBrowserHarness";
import { testLimit } from "../testTime";

test("NewArtifactDialog switches types and creates an artifact with the matching sessionKind without a duplicate prompt box", { skip: !browserExecutable, timeout: testLimit(60_000) }, async () => {
  const page = await openReviewPage(new URL("./newArtifact.mount.tsx", import.meta.url), `document.querySelectorAll(".new-artifact-type-pill").length === 2`,
    new URL("./newArtifact.neoastra.mount.ts", import.meta.url));
  try {
    assert.equal(await page.value(`!!document.querySelector(".new-artifact-prompt-input")`), false, "Prompt box is written in the opened session composer instead.");
    assert.equal(await page.value(`!!document.querySelector(".new-artifact-agent-chip")`), false, "Model/provider/prompt are chosen in the opened session composer instead.");
    await page.evaluate(`document.querySelectorAll(".new-artifact-type-pill")[1].click()`);
    await page.until(`document.querySelector(".new-artifact-type-summary")?.textContent.includes("board")`);
    await page.evaluate(`document.querySelector(".new-artifact-footer-actions button:last-child").click()`);
    await page.until("!!window.artifactDraft.result");
    assert.deepEqual(await page.value("[window.artifactDraft.result.sessionKind, window.artifactDraft.result.type.id]"),
      ["artifact/acme.board", "acme.board"]);
    assert.deepEqual(page.errors, []);
  } finally { await page.close(); }
});
