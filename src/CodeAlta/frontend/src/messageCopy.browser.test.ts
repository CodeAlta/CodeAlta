import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas } from "./statistics/browserHarness";
import { testLimit } from "./testTime";

const options = { entry: "../messageCopy.mount.tsx", fixture: "messageCopyFixture", rpcFixture: "../demo-api.ts" } as const;
test("message Copy loads hidden text, shows busy and actionable failure states, logs only codes, and retries", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  await withCanvas(async page => {
    await page.evaluate("messageCopyFixture.mode('held'); document.querySelector('.copy-markdown').click()");
    await page.until("document.querySelector('.copy-markdown').disabled", "Copying");
    assert.equal(await page.evaluate("document.querySelector('.copy-markdown').title"), "Copying…");
    assert.equal(await page.evaluate("messageCopyFixture.state.opened"), 1, "clipboard write starts before the read resolves");
    await page.evaluate("document.querySelector('.copy-markdown').click()");
    assert.equal(await page.evaluate("messageCopyFixture.state.reads"), 1, "a second click cannot start a second write");
    await page.evaluate("messageCopyFixture.release()");
    await page.until("!!document.querySelector('.copy-copied')", "Copied");
    assert.equal(await page.evaluate("messageCopyFixture.state.copies[0] === messageCopyFixture.full"), true);
    assert.equal(await page.evaluate("document.querySelector('.markdown-content').textContent.includes('THE HIDDEN END')"), false, "Copy does not expand the message");
    for (const [mode, code, words] of [["missing", "missing_record", "Reopen the session"], ["denied", "clipboard_denied", "Focus the CodeAlta window"]]) {
      await page.evaluate(`messageCopyFixture.mode('${mode}'); document.querySelector('.copy-markdown').click()`);
      await page.until(`!!document.querySelector('.message-copy-failure') && messageCopyFixture.state.reports.at(-1) === '${code}'`, "copy failure");
      assert.match(await page.evaluate<string>("document.querySelector('.copy-markdown').title"), new RegExp(words));
      assert.equal(await page.evaluate("document.querySelector('.copy-markdown').getAttribute('aria-label') === document.querySelector('.message-copy-failure').textContent"), true);
      assert.equal(await page.evaluate("document.querySelector('.message-copy-failure').getAttribute('role')"), "alert");
      assert.equal(await page.evaluate("messageCopyFixture.state.reports.at(-1)"), code);
      assert.equal(await page.evaluate("messageCopyFixture.state.copies.length"), 1, "no partial or failed copy replaces the clipboard");
      assert.doesNotMatch(await page.evaluate<string>("JSON.stringify(messageCopyFixture.state.reports) + document.querySelector('.message-copy-failure').textContent"), /private exception|HIDDEN END/);
    }
    await page.evaluate("messageCopyFixture.mode('ok'); document.querySelector('.copy-markdown').click()");
    await page.until("!!document.querySelector('.copy-copied')", "retry succeeds");
    assert.equal(await page.evaluate("document.querySelector('.message-copy-failure')"), null);
    assert.equal(await page.evaluate("messageCopyFixture.state.copies.length"), 2);
    await page.evaluate("messageCopyFixture.emptyPreview(); document.querySelector('.copy-markdown').click()");
    await page.until("messageCopyFixture.state.copies.length === 3", "copy when the preview omitted all text");
    assert.equal(await page.evaluate("messageCopyFixture.state.copies[2] === messageCopyFixture.full"), true);
  }, options);
});

test("a full expansion belongs to its reader and a retired row cannot copy a late read", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  await withCanvas(async page => {
    await page.click(".message-shortened-load");
    await page.until("document.querySelector('.markdown-content').textContent.includes('THE HIDDEN END')", "expanded message");
    await page.evaluate("messageCopyFixture.changeSession(); document.querySelector('.copy-markdown').click()");
    await page.until("!!document.querySelector('.copy-copied')", "copy of the new session");
    assert.equal(await page.evaluate("messageCopyFixture.state.copies[0]"), "A different session at the same offset");
    await page.evaluate("messageCopyFixture.mode('held'); document.querySelector('.copy-markdown').click()");
    await page.until("document.querySelector('.copy-markdown').disabled", "pending copy");
    await page.evaluate("messageCopyFixture.unmount(); messageCopyFixture.release()");
    // Let the fulfilled read, rejected Blob and clipboard completion all settle without a timer.
    await page.evaluate("new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))");
    assert.equal(await page.evaluate("messageCopyFixture.state.copies.length"), 1);
    assert.deepEqual(await page.evaluate("messageCopyFixture.state.reports"), []);
  }, options);
});
