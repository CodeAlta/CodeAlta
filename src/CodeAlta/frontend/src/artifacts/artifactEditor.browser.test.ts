import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { openReviewPage } from "../review/reviewBrowserHarness";
import { testLimit } from "../testTime";

const fixture = "window.editorFixture";
const editor = `document.querySelector(".board-editor")`;

test("the panel of the editor of a type: its script follows the artifact and its selection, and changes it through the operations of the type", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const page = await openReviewPage(new URL("./artifactEditor.mount.tsx", import.meta.url), `${editor}?.dataset.revision === "r1"`);
  try {
    // The panel is the script of the plugin of the type, drawn once, and told which artifact it is beside.
    assert.equal(await page.value(`document.querySelectorAll(".artifact-editor .board-editor").length`), 1);
    assert.equal(await page.value(`document.querySelector(".artifact-editor").getAttribute("aria-label")`), "Board");
    assert.equal(await page.value(`${editor}.dataset.artifact`), "acme.board:0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e");
    assert.equal(await page.value(`${editor}.dataset.selection`), "");

    // What the person selects in the page reaches the panel.
    await page.evaluate(`${fixture}.select(["card-1"])`);
    await page.until(`${editor}.dataset.selection === "card-1"`);

    // A property changed there is an operation of the type, run at the revision the tab shows; the panel then has the
    // revision the operation gave, and what the operation answered.
    await page.evaluate(`document.querySelector(".board-rename").click()`);
    await page.until(`${editor}.dataset.told === "done" && ${editor}.dataset.revision === "r2"`);
    assert.deepEqual(await page.value(`${fixture}.operations`), [{ operation: "set-title", input: { id: "card-1", title: "Ship the release" }, revision: "r1" }]);
    assert.deepEqual(await page.value(`${fixture}.said`), [`done {"revision":"r2","changed":["board.json"],"output":{"cards":2}}`]);

    // The artifact changed since the panel read it (an agent wrote a file): the tab shows it again, and the panel follows.
    await page.evaluate(`${fixture}.reread("r7")`);
    await page.until(`${editor}.dataset.revision === "r7"`);
    // An operation the host refuses, and one that finds the artifact changed, are said to the script as what they are.
    await page.evaluate(`${fixture}.answer = "refused"; document.querySelector(".board-rename").click()`);
    await page.until(`${editor}.dataset.told === "failed board.noCard"`);
    await page.evaluate(`${fixture}.answer = "changed"; document.querySelector(".board-rename").click()`);
    await page.until(`${editor}.dataset.told === "failed artifact.conflict"`);
    assert.deepEqual(await page.value(`${fixture}.operations.map(run => run.revision)`), ["r1", "r7", "r7"]);
    assert.equal(await page.value(`${editor}.dataset.revision`), "r7", "Nothing changed: the revision stays.");

    // The panel sets what is selected in the page, by the ids the type gives its elements: what is no such id is left out.
    await page.evaluate(`${fixture}.answer = "ok"; document.querySelector(".board-pick").click()`);
    await page.until(`${editor}.dataset.selection === "card-2"`);
    assert.deepEqual(await page.value(`${fixture}.selected`), [["card-2"]]);
    // What is not the name of an operation runs nothing.
    const ran = await page.value<number>(`${fixture}.operations.length`);
    await page.evaluate(`document.querySelector(".board-other").click()`);
    await page.until(`${editor}.dataset.told === "failed command_not_found"`);
    assert.equal(await page.value(`${fixture}.operations.length`), ran);

    // The tab draws the panel again, with another function for when it goes: the panel is not gone, and its script
    // still hears the artifact.
    const closed = await page.value<number>(`${fixture}.closed`);
    await page.evaluate(`${fixture}.render(true)`);
    await page.evaluate(`${fixture}.select(["card-4"])`);
    await page.until(`${editor}.dataset.selection === "card-4"`);
    assert.equal(await page.value(`${fixture}.closed`), closed, "A panel that is drawn again is not gone.");
    assert.ok(await page.value<number>(`${fixture}.left`) > 0, "The listener the script never ends hears the artifact while the panel is there.");

    // The panel is closed, once: what its script listened with hears nothing more, also what the script never ended.
    await page.evaluate(`${fixture}.render(false)`);
    await page.until(`!document.querySelector(".artifact-editor") && ${fixture}.closed === ${closed + 1}`);
    const [heard, left] = await page.value<number[]>(`[${fixture}.heard, ${fixture}.left]`);
    await page.evaluate(`${fixture}.select(["card-9"])`);
    await page.evaluate(`${fixture}.reread("r9")`);
    assert.deepEqual(await page.value(`[${fixture}.heard, ${fixture}.left, ${fixture}.closed]`), [heard, left, closed + 1]);
    assert.deepEqual(page.errors, [], "The page threw nothing and wrote no error.");
  } finally {
    await page.close();
  }
});
