import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { openReviewPage } from "../review/reviewBrowserHarness";
import { testLimit } from "../testTime";

test("changing artifact type reloads the Agent chip and discards a choice of the previous type", { skip: !browserExecutable, timeout: testLimit(60_000) }, async () => {
  const chip = 'document.querySelector(".new-artifact-agent-chip button.composer-selection")';
  const select = 'document.querySelector("#composer-agent-new-artifact")';
  const page = await openReviewPage(new URL("./newArtifact.mount.tsx", import.meta.url), `${chip}?.title.includes("page-agent")`,
    new URL("./newArtifact.neoastra.mount.ts", import.meta.url));
  try {
    await page.evaluate(`${chip}.click()`);
    await page.until(`${select}?.options.length === 2`);
    await page.evaluate(`${select}.value = "custom-page"; ${select}.dispatchEvent(new Event("change", { bubbles: true })); ${chip}.click()`);
    await page.until(`${chip}.title.includes("custom-page")`);
    await page.evaluate('document.querySelectorAll(".new-artifact-type-pill")[1].click()');
    await page.until(`${chip}.title.includes("board-author")`);
    await page.evaluate(`${chip}.click()`);
    await page.until(`${select}?.value === "board-author"`);
    assert.deepEqual(await page.value(`[...${select}.options].map(option => option.value)`), ["board-author"]);
    assert.deepEqual(await page.value("[...new Set(window.artifactDraft.scopes)]"), ["artifact/page", "artifact/acme.board"]);
    await page.evaluate(`${chip}.click(); document.querySelector(".new-artifact-footer-actions button:last-child").click()`);
    await page.until("!!window.artifactDraft.result");
    assert.deepEqual(await page.value("[window.artifactDraft.result.sessionKind, window.artifactDraft.result.sessionSettings.agentPromptId]"),
      ["artifact/acme.board", "board-author"]);
    assert.deepEqual(page.errors, []);
  } finally { await page.close(); }
});
