import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { openReviewPage } from "../review/reviewBrowserHarness";
import { testLimit } from "../testTime";

const fixture = "window.commentsFixture";
const sidebar = `document.querySelector('[data-surface="sidebar"]')`;
const inline = `document.querySelector('[data-surface="inline"]')`;

const setTextareaValue = (selector: string, value: string) => `(() => {
  const el = ${selector};
  Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value").set.call(el, ${JSON.stringify(value)});
  el.dispatchEvent(new Event("input", { bubbles: true }));
})()`;

test("editing an existing user comment works in both the sidebar and inline popover, and never offers edit on agent comments", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const page = await openReviewPage(
    new URL("./artifactComments.mount.tsx", import.meta.url),
    `${sidebar}?.querySelectorAll(".artifact-thread-comment").length === 2 && ${inline}?.querySelectorAll(".artifact-thread-comment").length === 2`,
  );
  try {
    // Only the user comment has an Edit button in both surfaces; the agent comment has none.
    assert.deepEqual(
      await page.value(`[
        ${sidebar}.querySelectorAll('.artifact-thread-comment[data-author="user"] .artifact-comment-edit-btn').length,
        ${sidebar}.querySelectorAll('.artifact-thread-comment[data-author="agent"] .artifact-comment-edit-btn').length,
        ${inline}.querySelectorAll('.artifact-thread-comment[data-author="user"] .artifact-comment-edit-btn').length,
        ${inline}.querySelectorAll('.artifact-thread-comment[data-author="agent"] .artifact-comment-edit-btn').length,
      ]`),
      [1, 0, 1, 0],
    );

    // Clicking Edit in the sidebar opens the inline editor without selecting the thread card, focuses at the end, and saves.
    await page.clickOn(`${sidebar}.querySelector('.artifact-comment-edit-btn')`);
    await page.until(`${sidebar}.querySelector('.artifact-comment-edit-form textarea') !== null`);
    assert.deepEqual(await page.value(`${fixture}.selected`), [], "Clicking Edit must not trigger thread card selection.");
    await page.evaluate(setTextareaValue(`${sidebar}.querySelector('.artifact-comment-edit-form textarea')`, "Make the title punchier."));
    await page.clickOn(`${sidebar}.querySelector('.artifact-comment-edit-form button.bp6-intent-primary')`);
    await page.until(`${sidebar}.querySelector('.artifact-comment-edit-form') === null`);
    assert.equal(await page.value(`${sidebar}.querySelector('.artifact-thread-comment[data-author="user"] p').textContent`), "Make the title punchier.");
    assert.equal(await page.value(`${sidebar}.querySelector('.artifact-thread-comment-edited')?.textContent`), "edited");
    assert.deepEqual(await page.value(`${fixture}.edits`), [{ source: "sidebar", threadId: "t1", commentId: "c1", body: "Make the title punchier." }]);

    // Failed save keeps the edit form open with what the person wrote so nothing is lost.
    await page.evaluate(`${fixture}.failNext = true;`);
    await page.clickOn(`${sidebar}.querySelector('.artifact-comment-edit-btn')`);
    await page.until(`${sidebar}.querySelector('.artifact-comment-edit-form textarea') !== null`);
    await page.evaluate(setTextareaValue(`${sidebar}.querySelector('.artifact-comment-edit-form textarea')`, "Keep this draft on error."));
    await page.clickOn(`${sidebar}.querySelector('.artifact-comment-edit-form button.bp6-intent-primary')`);
    await page.until(`${fixture}.edits.length === 2`);
    assert.equal(await page.value(`${sidebar}.querySelector('.artifact-comment-edit-form textarea')?.value`), "Keep this draft on error.");
    // Esc cancels sidebar editing.
    await page.evaluate(`${sidebar}.querySelector('.artifact-comment-edit-form textarea').dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))`);
    await page.until(`${sidebar}.querySelector('.artifact-comment-edit-form') === null`);

    // Inline popover: Edit via button, Esc cancels editing without closing the popover, then Enter saves.
    await page.clickOn(`${inline}.querySelector('.artifact-comment-edit-btn')`);
    await page.until(`${inline}.querySelector('.artifact-inline-edit-form textarea') !== null`);
    await page.evaluate(`${inline}.querySelector('.artifact-inline-edit-form textarea').dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))`);
    await page.until(`${inline}.querySelector('.artifact-inline-edit-form') === null`);
    assert.equal(await page.value(`${fixture}.popoverClosed`), 0, "Esc while editing cancels edit without closing the inline popover.");

    // Double-clicking the comment text in the inline popover also enters edit mode, and Enter saves.
    await page.evaluate(`${inline}.querySelector('.artifact-thread-comment[data-author="user"] p').dispatchEvent(new MouseEvent('dblclick', { bubbles: true }))`);
    await page.until(`${inline}.querySelector('.artifact-inline-edit-form textarea') !== null`);
    await page.evaluate(setTextareaValue(`${inline}.querySelector('.artifact-inline-edit-form textarea')`, "Edited right on the pin."));
    await page.evaluate(`${inline}.querySelector('.artifact-inline-edit-form textarea').dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }))`);
    await page.until(`${inline}.querySelector('.artifact-inline-edit-form') === null`);
    assert.equal(await page.value(`${inline}.querySelector('.artifact-thread-comment[data-author="user"] p').textContent`), "Edited right on the pin.");
    assert.deepEqual(await page.value(`${fixture}.edits.at(-1)`), { source: "inline", threadId: "t1", commentId: "c1", body: "Edited right on the pin." });

    assert.deepEqual(page.errors, [], "The page threw nothing and wrote no error.");
  } finally {
    await page.close();
  }
});
