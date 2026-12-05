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

test("editing and removing existing comments work in both the sidebar and inline popover, and never offer edit/delete on agent comments", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const page = await openReviewPage(
    new URL("./artifactComments.mount.tsx", import.meta.url),
    `${sidebar}?.querySelectorAll(".artifact-thread-comment").length === 3 && ${inline}?.querySelectorAll(".artifact-thread-comment").length === 3`,
  );
  try {
    // User comments have Edit buttons (2), reply has a comment-level Delete button (1), and the agent comment has neither.
    assert.deepEqual(
      await page.value(`[
        ${sidebar}.querySelectorAll('.artifact-thread-comment[data-author="user"] .artifact-comment-edit-btn:not(.artifact-comment-delete-btn)').length,
        ${sidebar}.querySelectorAll('.artifact-thread-comment[data-author="user"] .artifact-comment-delete-btn').length,
        ${sidebar}.querySelectorAll('.artifact-thread-comment[data-author="agent"] .artifact-comment-edit-btn').length,
        ${inline}.querySelectorAll('.artifact-thread-comment[data-author="user"] .artifact-comment-edit-btn:not(.artifact-comment-delete-btn)').length,
        ${inline}.querySelectorAll('.artifact-thread-comment[data-author="user"] .artifact-comment-delete-btn').length,
        ${inline}.querySelectorAll('.artifact-thread-comment[data-author="agent"] .artifact-comment-edit-btn').length,
      ]`),
      [2, 1, 0, 2, 1, 0],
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

    // Inline popover: Edit via button, Esc cancels editing without closing the popover, then double-click + Enter saves.
    await page.clickOn(`${inline}.querySelector('.artifact-comment-edit-btn')`);
    await page.until(`${inline}.querySelector('.artifact-inline-edit-form textarea') !== null`);
    await page.evaluate(`${inline}.querySelector('.artifact-inline-edit-form textarea').dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))`);
    await page.until(`${inline}.querySelector('.artifact-inline-edit-form') === null`);
    assert.equal(await page.value(`${fixture}.popoverClosed`), 0, "Esc while editing cancels edit without closing the inline popover.");

    await page.evaluate(`${inline}.querySelector('.artifact-thread-comment[data-author="user"] p').dispatchEvent(new MouseEvent('dblclick', { bubbles: true }))`);
    await page.until(`${inline}.querySelector('.artifact-inline-edit-form textarea') !== null`);
    await page.evaluate(setTextareaValue(`${inline}.querySelector('.artifact-inline-edit-form textarea')`, "Edited right on the pin."));
    await page.evaluate(`${inline}.querySelector('.artifact-inline-edit-form textarea').dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }))`);
    await page.until(`${inline}.querySelector('.artifact-inline-edit-form') === null`);
    assert.equal(await page.value(`${inline}.querySelector('.artifact-thread-comment[data-author="user"] p').textContent`), "Edited right on the pin.");
    assert.deepEqual(await page.value(`${fixture}.edits.at(-1)`), { source: "inline", threadId: "t1", commentId: "c1", body: "Edited right on the pin." });

    // Deleting an individual user reply asks for confirmation (Keep / Delete), then removes only that reply.
    await page.clickOn(`${sidebar}.querySelector('.artifact-comment-delete-btn')`);
    await page.until(`${sidebar}.querySelector('.artifact-thread-comment-actions button.bp6-intent-danger') !== null`);
    // Clicking Keep cancels without deleting.
    await page.clickOn(`${sidebar}.querySelector('.artifact-thread-comment-actions button:not(.bp6-intent-danger)')`);
    await page.until(`${sidebar}.querySelector('.artifact-thread-comment-actions button.bp6-intent-danger') === null`);
    assert.equal(await page.value(`${fixture}.deletes.length`), 0);
    // Confirming Delete removes only c3.
    await page.clickOn(`${sidebar}.querySelector('.artifact-comment-delete-btn')`);
    await page.until(`${sidebar}.querySelector('.artifact-thread-comment-actions button.bp6-intent-danger') !== null`);
    await page.clickOn(`${sidebar}.querySelector('.artifact-thread-comment-actions button.bp6-intent-danger')`);
    await page.until(`${sidebar}.querySelectorAll('.artifact-thread-comment').length === 2`);
    assert.deepEqual(await page.value(`${fixture}.deletes`), [{ source: "sidebar", threadId: "t1", commentId: "c3" }]);

    // Deleting the whole thread from the inline popover asks Keep / Delete and removes the thread completely.
    await page.clickOn(`${inline}.querySelector('.artifact-inline-thread-actions button[title="Delete comment"]')`);
    await page.until(`${inline}.querySelector('.artifact-inline-thread-actions button.bp6-intent-danger') !== null`);
    await page.clickOn(`${inline}.querySelector('.artifact-inline-thread-actions button.bp6-intent-danger')`);
    await page.until(`${sidebar}.querySelectorAll('.artifact-thread').length === 0`);
    assert.deepEqual(await page.value(`${fixture}.deletes.at(-1)`), { source: "inline", threadId: "t1", commentId: null });

    assert.deepEqual(page.errors, [], "The page threw nothing and wrote no error.");
  } finally {
    await page.close();
  }
});
