import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { browserExecutable } from "../../browserTarget";
import { openReviewPage } from "../../review/reviewBrowserHarness";
import { testLimit } from "../../testTime";
import { session } from "../fixtureServer";

test("the view of the Explorer draws the phone's cards in its own root, follows their live state, and a card opens its session", { skip: !browserExecutable, timeout: testLimit(90_000) }, async () => {
  const page = await openReviewPage(new URL("./explorerSessions.mount.ts", import.meta.url), "typeof window.explorer === 'object'");
  try {
    const css = await readFile(new URL("../mobile.css", import.meta.url), "utf8");
    const sessions = [
      session("root", "Refactor the parser into modules", "p1", 2),
      session("c1", "Map the tokenizer", "p1", 1, { live: "running", kind: "activity", line: null,
        activity: { state: "running", headline: "Reading the grammar", thoughts: 1, tools: 3, succeeded: 2, failed: 0, running: 1, startedAt: new Date().toISOString() } }, { parentId: "root" }),
      session("s2", "Write the docs of the site, with a title long enough to wrap", "p2", 5, { line: "The install page is written." }),
      session("s3", "Fix the flaky test", "p1", 30),
    ];
    await page.evaluate(`window.explorer.start(${JSON.stringify(css)}, ${JSON.stringify({ sessions, next: sessions.length, hasMore: false, parents: [], machine: "desk" })})`);
    const shadow = "document.getElementById('root').shadowRoot";
    await page.until(`${shadow}?.querySelectorAll('.row').length === 3`, `[...${shadow}?.querySelectorAll('.row') ?? []].map(row => row.dataset.id)`);

    // The phone's list: the latest activity first, the sub-agent folded under its parent, drawn with the phone's styles.
    assert.deepEqual(await page.value<string[]>(`[...${shadow}.querySelectorAll('.row')].map(row => row.dataset.id)`), ["root", "s2", "s3"]);
    assert.equal(await page.value(`${shadow}.querySelector('.row[data-id="root"] .subagents-count').textContent`), "1 sub-agent");
    assert.equal(await page.value(`getComputedStyle(${shadow}.querySelector('.card')).borderRadius`), "10px", "the phone's style sheet draws the cards");
    assert.equal(await page.value(`${shadow}.querySelector('.row[data-id="s2"] .line').textContent`), "The install page is written.");
    assert.equal(await page.value(`${shadow}.querySelectorAll('.card-archive').length`), 0, "no archive: the window has its own");
    assert.notEqual(await page.value(`(() => { const probe = document.body.appendChild(Object.assign(document.createElement('div'), { className: 'card' }));
      const radius = getComputedStyle(probe).borderRadius; probe.remove(); return radius; })()`), "10px", "and nothing of it reaches the window");
    assert.equal(await page.value(`${shadow}.host.scrollWidth <= ${shadow}.host.clientWidth`), true, "no horizontal overflow in a narrow rail");

    // A live state draws its card again, as on the phone.
    await page.evaluate(`window.explorer.push({ id: "s3", projectId: "p1", live: "running", kind: "assistant", line: "Rerunning the test", at: new Date().toISOString(), activity: null, canSteer: false })`);
    await page.until(`${shadow}.querySelector('.row[data-id="s3"] .card').classList.contains('running')`);
    assert.equal(await page.value(`${shadow}.querySelector('.row[data-id="s3"] .line').textContent`), "Rerunning the test");

    // A card opens its session in the window, not the phone's page of it.
    await page.evaluate(`${shadow}.querySelector('.row[data-id="s2"] .card-link').click()`);
    assert.deepEqual(await page.value("window.explorer.opened"), ["s2"]);
    assert.equal(await page.value("location.hash"), "");
    assert.deepEqual(page.errors, []);
  } finally {
    await page.close();
  }
});
