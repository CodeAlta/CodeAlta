import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { openReviewPage } from "../review/reviewBrowserHarness";
import { testLimit } from "../testTime";

const fixture = "window.exportFixture";
const strip = `document.querySelector(".artifact-export")`;
const button = (text: string) => `[...document.querySelectorAll(".artifact-export button")].find(candidate => candidate.textContent.includes(${JSON.stringify(text)}))`;
// The list of formats and places: a button that opens a menu of options.
const list = `document.querySelector(".artifact-export .artifact-export-format:not(:disabled)")`;
const options = `[...document.querySelectorAll(".ca-menu-select-menu [role=option]")]`;
const finding = { path: "notes.md", line: 3, rule: "known-secret", preview: "(28 characters)" };

test("what waits to leave an artifact is answered when its strip goes, and a place that changed is read again", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const page = await openReviewPage(new URL("./artifactExport.mount.tsx", import.meta.url), `!!${list}`);
  // Chooses the place of the store in the list, as a person does, then asks to keep the artifact there.
  const push = async (pushes: number) => {
    await page.evaluate(`if (${options}.length === 0) ${list}.click()`);
    await page.until(`${options}.length === 2`);
    await page.evaluate(`${options}.at(-1).querySelector(".bp6-menu-item").click()`);
    await page.until(`!!${button("Keep in the store")}`);
    await page.evaluate(`${button("Keep in the store")}.click()`);
    await page.until(`${fixture}.pushes.length === ${pushes} && !!${fixture}.answer`);
  };
  const answer = (result: object) => page.evaluate(`(() => { const give = ${fixture}.answer; ${fixture}.answer = null; give(${JSON.stringify(result)}); })()`);
  try {
    // A place says who its store is signed in as, and is named to the host by what the list gave for it.
    await page.evaluate(`${list}.click()`);
    await page.until(`${options}.length === 2`);
    assert.equal(await page.value(`${options}.at(-1).textContent`), "Acme Drive (ada@example.com) — My Drive");
    assert.equal(await page.value(`${options}[0].textContent`), "CodeAlta artifact (.alta-artifact.zip)");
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
    await page.until(`!!${list}`);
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
    await page.until(`!!${list}`);
    await push(3);
    await answer({ status: "changed", findings: [], losses: [], stored: { revision: null, currentRevision: null, conflict: false } });
    await page.until(`${fixture}.changed === 1 && ${strip}.querySelector('[role="alert"]')?.textContent.includes("Choose again")`);
    assert.equal(await page.value(`${fixture}.decisions.length`), 2);
    assert.deepEqual(page.errors, [], "The page threw nothing and wrote no error.");
  } finally {
    await page.close();
  }
});

test("what a format keeps is checked again when its options change, not when its host draws it again", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const page = await openReviewPage(new URL("./artifactExport.mount.tsx", import.meta.url), `!!${list}`);
  try {
    await page.evaluate(`${fixture}.render(true, true)`);
    await page.until(`${fixture}.previews.length > 0 && !document.querySelector(".artifact-export .artifact-trust-note")`);
    const checked = await page.value<number>(`${fixture}.previews.length`);
    // The host gives new functions at each of its renders: the strip does not check again, and no note comes and goes.
    for (let i = 0; i < 5; i++) {
      await page.evaluate(`${fixture}.render(true, true)`);
      await page.frames();
    }
    assert.equal(await page.value(`${fixture}.previews.length`), checked);
    assert.equal(await page.value(`${fixture}.previews.at(-1)`), `html {"navigation":{"buttons":false,"swipe":false}}`);
    // The options of a section are shown under its name.
    assert.equal(await page.value(`document.querySelector('.artifact-export [role=group]')?.getAttribute('aria-label')`), "Navigation");

    await page.evaluate(`document.querySelectorAll(".artifact-export [role=group] input[type=checkbox]")[1].click()`);
    await page.until(`${fixture}.previews.length === ${checked + 1}`);
    assert.equal(await page.value(`${fixture}.previews.at(-1)`), `html {"navigation":{"buttons":false,"swipe":true}}`);
    assert.deepEqual(page.errors, [], "The page threw nothing and wrote no error.");
  } finally {
    await page.close();
  }
});
