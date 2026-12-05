import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { openReviewPage } from "../review/reviewBrowserHarness";
import { testLimit } from "../testTime";

const fixture = "window.tweaksFixture";
const second = `document.querySelector('[data-panel="second"]')`;

test("the label of a tweak acts on the control of its own panel, whatever another artifact's panel in the window has", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const page = await openReviewPage(new URL("./artifactTweaks.mount.tsx", import.meta.url), `document.querySelectorAll(".artifact-tweaks").length === 2`);
  try {
    // Two panels with a tweak of the same id: no input of the window has the id of another.
    const ids = await page.value<string[]>(`[...document.querySelectorAll(".artifact-tweaks [id]")].map(element => element.id)`);
    assert.equal(new Set(ids).size, ids.length, ids.join(" "));
    // A click on the label of the second panel changes the tweak of the second panel, and nothing of the first.
    await page.clickOn(`${second}.querySelector('.artifact-tweak[data-kind="boolean"] label')`);
    await page.until(`${fixture}.changes.length === 1`);
    assert.deepEqual(await page.value(`${fixture}.changes`), [{ panel: "second", id: "compact", value: "true" }]);
    // A list that has no value yet says so, and choosing its first choice is a choice.
    const lists = `${second}.querySelectorAll('.artifact-tweak[data-kind="select"] select')`;
    const choose = (list: string, text: string) => `(() => { const list = ${list}, option = [...list.options].find(candidate => candidate.textContent === ${JSON.stringify(text)});
      Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, "value").set.call(list, option.value); list.dispatchEvent(new Event("change", { bubbles: true })); })()`;
    assert.deepEqual(await page.value(`[${lists}[0].selectedOptions[0].textContent, ${lists}[0].options.length]`), ["—", 3]);
    await page.evaluate(choose(`${lists}[0]`, "dense"));
    await page.until(`${fixture}.changes.length === 2`);
    assert.deepEqual(await page.value(`${fixture}.changes[1]`), { panel: "second", id: "mode", value: "dense" });
    // A choice that is the empty text is a choice: it is not the list that has no value.
    assert.deepEqual(await page.value(`[${lists}[1].selectedOptions[0].textContent, ${lists}[1].options.length]`), ["px", 2]);
    await page.evaluate(choose(`${lists}[1]`, ""));
    await page.until(`${fixture}.changes.length === 3`);
    assert.deepEqual(await page.value(`${fixture}.changes[2]`), { panel: "second", id: "suffix", value: "" });
    assert.deepEqual(page.errors, [], "The page threw nothing and wrote no error.");
  } finally {
    await page.close();
  }
});
