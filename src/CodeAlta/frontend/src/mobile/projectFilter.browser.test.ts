import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { testLimit } from "../testTime";
import { session } from "./fixtureServer";
import { openPhone } from "./phoneBrowser";

test("the funnel searches labels and projects together and changes only matching checks", { skip: !browserExecutable, timeout: testLimit(60_000) }, async () => {
  const phone = await openPhone(({ state }) => {
    state.sessions = [session("a", "Parse", "p1", 1), session("b", "Publish", "p2", 2)];
    state.projects.push({ id: "p3", name: "tools", path: "/infra/build", space: state.spaces[0] });
    state.labels = [{ id: "dev", name: "Development", projects: ["p1", "p3"] }, { id: "ci", name: "Development › CI", projects: ["p3"] }];
  }, process.env.CODEALTA_SHOTS ?? "");
  const { click, evaluate, waitFor } = phone;
  const search = (text: string) => evaluate(`(() => { const input = document.querySelector("#filter-search");
    input.value = ${JSON.stringify(text)}; input.dispatchEvent(new Event("input")); })()`);
  const checked = () => evaluate<string[]>("[...document.querySelectorAll('#sheet-list button.on')].map(b => b.dataset.project)");
  try {
    await phone.signIn();
    await click("#filter");
    await waitFor('!document.getElementById("sheet").hidden', "project and label filter");
    await click('[data-label="dev"]');
    assert.deepEqual(await checked(), ["p1", "p3"]);
    await click('[data-project="p3"]');
    assert.equal(await evaluate(`document.querySelector('[data-label="dev"]').getAttribute('aria-pressed')`), "mixed");
    await phone.shot("project-filter.png");
    await search(" CI ");
    assert.deepEqual(await phone.texts("#sheet-list li:not([hidden]) button small"), ["Work /infra/build"]);
    await click("#filter-all");
    assert.deepEqual(await checked(), ["p1", "p3"]);
    await search("/INFRA");
    await click("#filter-clear");
    assert.deepEqual(await checked(), ["p1"]);
    await search("no matches");
    assert.equal(await evaluate('document.getElementById("filter-note").hidden'), false);
    await search("");
    await click("#filter-all");
    assert.deepEqual(await checked(), ["p1", "p2", "p3"]);
    await click("#filter-clear");
    assert.deepEqual(await checked(), []);
    await click('[data-label="dev"]');
    await click("#filter-done");
    await waitFor('document.querySelectorAll("#sessions .row").length === 1', "only the label's sessions");
    assert.deepEqual(await phone.rows(), ["a"]);
    await click("#filter");
    await waitFor('!document.getElementById("sheet").hidden', "reopen the filter");
    assert.equal(await evaluate('document.getElementById("filter-search").value'), "");
    assert.deepEqual(await checked(), ["p1", "p3"]);
    await phone.command("Emulation.setDeviceMetricsOverride", { width: 320, height: 480, deviceScaleFactor: 2, mobile: true });
    await evaluate("document.documentElement.dataset.fontStep = '5'");
    await waitFor("document.querySelector('#sheet').clientHeight <= 480", "the sheet follows the visible viewport");
    assert.ok(await evaluate(`[...document.querySelectorAll('#sheet .sheet-panel, #filter-results, #sheet button')].every(e =>
      e.scrollWidth <= e.clientWidth && e.getBoundingClientRect().height >= 44)`), "the sheet fits at large text with touch targets");
    await phone.shot("project-filter-narrow.png");
    assert.deepEqual(phone.failures, []);
  } finally {
    await phone.close();
  }
});
