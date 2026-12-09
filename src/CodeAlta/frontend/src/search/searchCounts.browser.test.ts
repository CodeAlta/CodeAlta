import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas } from "../statistics/browserHarness";
import { testLimit } from "../testTime";

// The categories of the search window in headless Edge: one that the host was not asked about says so, not 0.

const options = { entry: "../search/searchCounts.mount.tsx", fixture: "searchCountsFixture", rpcFixture: "../demo-api.ts", width: 1100, height: 800 } as const;
const tab = (name: string) => `[...document.querySelectorAll('.global-search-categories button')].find(button => button.textContent.startsWith('${name}'))`;
const count = (name: string) => `${tab(name)}?.querySelector('.global-search-count')?.textContent`;

test("a category not searched yet says ? until it is chosen, and keeps its number after", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await page.until("document.activeElement?.id === 'search-input'", "the search opened");
    assert.equal(await page.evaluate(count("Sessions")), undefined, "Nothing typed, no counts.");

    // Ctrl+F opens on Sessions: what the page ranks itself is known, what the host finds was not asked for.
    await page.type("review");
    await page.until(`${count("Sessions")} === '1'`, "the sessions found");
    assert.equal(await page.evaluate(count("Projects")), "0", "A category searched that found nothing says 0.");
    for (const name of ["Conversations", "Work items", "Files", "Docs", "Tools"]) {
      assert.equal(await page.evaluate(count(name)), "?", name);
      assert.equal(await page.evaluate(`${tab(name)}.dataset.empty`), undefined, `${name} is not shown as empty.`);
    }
    assert.equal(await page.evaluate(`${tab("Projects")}.dataset.empty`), "true");
    assert.deepEqual(await page.evaluate("searchCountsFixture.state.asked"), [], "The index was not asked.");

    // Choosing a category searches it; going back keeps what it found.
    await page.evaluate(`${tab("Conversations")}.click()`);
    await page.until(`${count("Conversations")} === '2'`, "the conversations found");
    assert.equal(await page.evaluate(count("Docs")), "?");
    await page.evaluate(`${tab("Sessions")}.click()`);
    await page.until(`document.querySelector('.global-search-row[data-kind="session"]')`, "the sessions shown");
    assert.equal(await page.evaluate(count("Conversations")), "2");

    // All searches everything.
    await page.evaluate(`${tab("All")}.click()`);
    await page.until(`${count("Docs")} === '1' && ${count("Work items")} === '1' && ${count("Files")} === '1' && ${count("Tools")} === '0'`, "every category answered");

    // Another text is not known yet, while the host works too.
    await page.evaluate("searchCountsFixture.hold()");
    await page.type("s");
    await page.until(`${count("Conversations")} === '?' && ${count("Docs")} === '?'`, "what was found for the other text is not shown as found for this one");
    await page.evaluate("searchCountsFixture.release()");
    await page.until(`${count("Conversations")} === '2'`, "the answer for this text");
  }, options);
});

const orderSelect = "document.querySelector('.global-search-group .global-search-order select')";
const orderKey = "codealta.desktop.search.conversationOrder.v1";

test("the order of the conversations is chosen in the window, asked of the host, and kept", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await page.until("document.activeElement?.id === 'search-input'", "the search opened");
    await page.type("review");
    assert.equal(await page.evaluate(orderSelect), null, "Sessions has no order to choose.");

    // Conversations asks for the soft preference for the newer, until another order was chosen.
    await page.evaluate(`${tab("Conversations")}.click()`);
    await page.until(`${orderSelect}?.value === 'recent'`, "the order shown");
    await page.until("searchCountsFixture.state.orders.at(-1) === 'recent'", "the host asked in that order");

    // A choice is asked again, and kept for the next time the window opens.
    await page.evaluate(`{ const select = ${orderSelect};
      Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, 'value').set.call(select, 'newest'); select.dispatchEvent(new Event('change', { bubbles: true })); }`);
    await page.until("searchCountsFixture.state.orders.at(-1) === 'newest'", "the host asked in the new order");
    assert.equal(await page.evaluate(`localStorage.getItem('${orderKey}')`), "newest");

    // The same order shows on the group of the conversations and on that of the work items, in every category.
    await page.evaluate(`${tab("All")}.click()`);
    await page.until(`document.querySelectorAll('.global-search-group .global-search-order').length === 2 && ${orderSelect}.value === 'newest'`, "the order on the groups of the conversations and the work items");
    await page.evaluate(`localStorage.removeItem('${orderKey}')`);
  }, options);
});
