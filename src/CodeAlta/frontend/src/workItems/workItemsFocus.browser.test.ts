import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas } from "../statistics/browserHarness";
import { testLimit } from "../testTime";

const options = { entry: "../workItems/workItemsFocus.mount.tsx", fixture: "focusFixture", rpcFixture: "../demo-api.ts", width: 1100, height: 700,
  styles: ["../workItems/workItems.css"] } as const;
// Tag chips give rows fractional heights, but the browser rounds the scroll position to a pixel.
const selectedInView = `(() => { const list = document.querySelector('.work-list'), row = document.querySelector('.work-row[data-selected]');
  if (!row) return null; const box = row.getBoundingClientRect(), frame = list.getBoundingClientRect(); return box.top >= frame.top - 0.5 && box.bottom <= frame.bottom + 0.5; })()`;

test("the Tags control switches between OR and AND and clears with the selection or a request to show a task", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  await withCanvas(async page => {
    const mode = '[role="radiogroup"][aria-label="Combine tags"] [role="radio"]';
    const selected = `document.querySelector('${mode}[aria-checked="true"]')?.textContent`;
    const checkRows = async (count: number) => {
      await page.until(`document.querySelectorAll('.work-row').length === ${count}`, `${count} tasks`);
      assert.equal(await page.evaluate(`document.querySelector('.work-stages .work-count').textContent`), String(count));
    };
    await checkRows(40);
    await page.click(".work-tag-filter");
    await page.clickText(".work-tag-menu .work-tag", "billing");
    await checkRows(2);
    assert.equal(await page.evaluate(selected), undefined);
    await page.clickText(".work-tag-menu .work-tag", "complex");
    await page.key("Escape", 27);
    await page.until(`${selected} === 'OR'`, "OR selected by default");
    await checkRows(2);
    assert.equal(await page.evaluate(`document.querySelectorAll('${mode}')[1].title`), "Show the tasks that have all the chosen tags");
    await page.resize(420, 700);
    await page.clickText(mode, "AND");
    await checkRows(1);
    assert.equal(await page.evaluate(`document.querySelector('.work-row strong').textContent`), "Task 1");
    await page.key("ArrowLeft", 37);
    await checkRows(2);
    assert.equal(await page.evaluate(selected), "OR");
    await page.key("ArrowRight", 39);
    await checkRows(1);
    await page.click(".work-tag-filter");
    await page.clickText(".work-tag-menu .work-tag", "web");
    await checkRows(0);
    assert.equal(await page.evaluate(`document.querySelector('.work-list .work-empty').textContent`), "No work item matches.");
    await page.clickText(".work-tag-menu .bp6-menu-item", "Show every tag");
    await checkRows(40);
    assert.equal(await page.evaluate(selected), undefined);
    await page.click(".work-tag-filter");
    await page.clickText(".work-tag-menu .work-tag", "billing");
    await page.clickText(".work-tag-menu .work-tag", "web");
    await page.key("Escape", 27);
    await checkRows(3);
    assert.equal(await page.evaluate(selected), "OR");
    await page.clickText(mode, "AND");
    await checkRows(0);
    await page.evaluate(`focusFixture.focus({ projectId: "p", key: focusFixture.key(40) })`);
    await checkRows(40);
    assert.equal(await page.evaluate(selected), undefined);
  }, options);
});

test("a task another part of the window asks for is selected and scrolled into view", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelectorAll('.work-row').length === 40`, "the forty tasks");
    assert.equal(await page.evaluate(`document.querySelector('.work-list').scrollHeight > document.querySelector('.work-list').clientHeight`), true, "the list scrolls");
    await page.evaluate(`focusFixture.focus({ projectId: "p", key: focusFixture.key(40) })`);
    await page.until(`document.querySelector('.work-row[data-selected] strong')?.textContent === 'Task 40'`, "the last task selected");
    await page.until(`${selectedInView} === true`, "the selected task scrolled into view");
    // Asked again after the list was scrolled back to the top: the task is brought into view once more.
    await page.evaluate(`document.querySelector('.work-list').scrollTop = 0`);
    await page.until(`${selectedInView} === false`, "the list back at the top");
    await page.evaluate(`focusFixture.focus({ projectId: "p", key: focusFixture.key(40) })`);
    await page.until(`${selectedInView} === true`, "the same task brought into view again");
  }, options);
});
