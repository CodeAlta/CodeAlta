import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { openReviewPage } from "../review/reviewBrowserHarness";
import { testLimit } from "../testTime";

const fixture = "window.exportFixture";
const strip = `document.querySelector(".artifact-export")`;
const button = (text: string) => `[...document.querySelectorAll(".artifact-export button")].find(candidate => candidate.textContent.includes(${JSON.stringify(text)}))`;
// Chooses the place of the store in the list, as a person does, then asks to keep the artifact there.
const keep = `(() => {
  const list = document.querySelector(".artifact-export select");
  const place = [...list.options].find(option => option.value.startsWith("place:"));
  Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, "value").set.call(list, place.value);
  list.dispatchEvent(new Event("change", { bubbles: true }));
})()`;
const finding = { path: "notes.md", line: 3, rule: "known-secret", preview: "(28 characters)" };

test("what waits to leave an artifact is answered when its strip goes, and a place that changed is read again", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const page = await openReviewPage(new URL("./artifactExport.mount.tsx", import.meta.url), `${strip}?.querySelector("select")?.options.length === 2`);
  const push = async (pushes: number) => {
    await page.evaluate(keep);
    await page.until(`!!${button("Keep in the store")}`);
    await page.evaluate(`${button("Keep in the store")}.click()`);
    await page.until(`${fixture}.pushes.length === ${pushes} && !!${fixture}.answer`);
  };
  const answer = (result: object) => page.evaluate(`(() => { const give = ${fixture}.answer; ${fixture}.answer = null; give(${JSON.stringify(result)}); })()`);
  try {
    // A place says who its store is signed in as, and is named to the host by what the list gave for it.
    assert.equal(await page.value(`[...${strip}.querySelectorAll("option")].at(-1).textContent`), "Acme Drive (ada@example.com) — My Drive");
    await push(1);
    assert.deepEqual(await page.value(`${fixture}.pushes`), [{ choice: "c1", includeReview: false }]);

    // The strip goes while what leaves is still prepared. Secrets are then found: nobody is there to decide, and
    // the host is told no, once, so that nothing waits and nothing leaves.
    await page.evaluate(`${fixture}.render(false)`);
    await page.until(`!${strip}`);
    await answer({ status: "secrets", exportId: "x1", findings: [finding], losses: [] });
    await page.until(`${fixture}.decisions.length === 1`);
    assert.deepEqual(await page.value(`${fixture}.decisions`), [{ exportId: "x1", allow: false }]);

    // Secrets found while the strip is there wait for the person; the strip goes before they decide: no, once.
    await page.evaluate(`${fixture}.render(true)`);
    await page.until(`${strip}?.querySelector("select")?.options.length === 2`);
    await push(2);
    await answer({ status: "secrets", exportId: "x2", findings: [finding], losses: [] });
    await page.until(`!!${button("Let them leave")}`);
    assert.equal(await page.value(`${fixture}.decisions.length`), 1, "Nothing is decided for the person while the strip is there.");
    await page.evaluate(`${fixture}.render(false)`);
    await page.until(`${fixture}.decisions.length === 2`);
    assert.deepEqual(await page.value(`${fixture}.decisions.at(-1)`), { exportId: "x2", allow: false });

    // What was chosen is no longer what the list showed (somebody signed in as another account): it is said, and
    // the list is read again.
    await page.evaluate(`${fixture}.render(true)`);
    await page.until(`${strip}?.querySelector("select")?.options.length === 2`);
    await push(3);
    await answer({ status: "changed", findings: [], losses: [], stored: { revision: null, currentRevision: null, conflict: false } });
    await page.until(`${fixture}.changed === 1 && ${strip}.querySelector('[role="alert"]')?.textContent.includes("Choose again")`);
    assert.equal(await page.value(`${fixture}.decisions.length`), 2);
    assert.deepEqual(page.errors, [], "The page threw nothing and wrote no error.");
  } finally {
    await page.close();
  }
});
