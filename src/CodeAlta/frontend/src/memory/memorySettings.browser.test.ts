import assert from "node:assert/strict";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { build, type Plugin } from "esbuild";
import { primaryModifier } from "../browserTarget";
import { edge, withCanvas, type Page } from "../statistics/browserHarness";
import { testLimit } from "../testTime";

const editorWorker: Plugin = { name: "editor-worker", setup(bundle) {
  bundle.onResolve({ filter: /^monaco-editor\/.*\?worker$/ }, args => ({ path: args.path, namespace: "fixture-worker" }));
  bundle.onLoad({ filter: /.*/, namespace: "fixture-worker" }, async () => {
    const worker = await build({ entryPoints: [fileURLToPath(new URL("../../node_modules/monaco-editor/esm/vs/editor/editor.worker.js", import.meta.url))],
      bundle: true, platform: "browser", format: "iife", write: false });
    return { loader: "js", contents: `export default class extends Worker { constructor() {
      const url=URL.createObjectURL(new Blob([${JSON.stringify(worker.outputFiles[0].text)}],{type:"text/javascript"}));
      super(url); URL.revokeObjectURL(url);
    } }` };
  });
} };

const options = { entry: "../memory/memorySettings.mount.tsx", fixture: "memoryFixture", rpcFixture: "../demo-api.ts",
  styles: ["../spaces/spaces.css", "../markdownEditor/markdownEditor.css", "../memory/memory.css"], width: 1400, height: 1100, plugins: [editorWorker] } as const;

// Sets the value of a field as the user does: React reads the input or change event.
const set = (selector: string, value: string, element: "HTMLInputElement" | "HTMLTextAreaElement" | "HTMLSelectElement" = "HTMLInputElement") => `(() => {
  const field = document.querySelector(${JSON.stringify(selector)});
  Object.getOwnPropertyDescriptor(${element}.prototype, 'value').set.call(field, ${JSON.stringify(value)});
  field.dispatchEvent(new Event(${element === "HTMLSelectElement" ? "'change'" : "'input'"}, { bubbles: true })); return true; })()`;
const calls = (name: string) => `memoryFixture.state.calls.filter(call => call.name === ${JSON.stringify(name)}).map(call => call.request)`;
const rows = ".memory-explorer .memory-rows > li.memory-row-item";
const names = `[...document.querySelectorAll('.memory-explorer .memory-row-name')].map(name => name.textContent)`;
const row = (id: string) => `.memory-explorer .memory-row[data-memory-id="${id}"]`;
const detail = "document.querySelector('.memory-explorer .memory-detail')";
const pageTab = (name: string) => `.memory-page-tabs [data-memory-page-tab="${name}"]`;
const panel = `document.querySelector('.memory-panel')?.dataset.memoryPanel`;
// What the page says of the last action: done, or not done with what the host said.
const notice = `document.querySelector('.memory-settings [role=status].bp6-callout, .memory-settings [role=alert].bp6-callout')?.textContent`;
// A tier of what waits, in the banner or among the proposals, and what its heading says: its count, what is checked and its button.
const tier = (within: string, name: string) => `${within} .memory-triage[data-review-tier="${name}"]`;
const tierHeading = (group: string) => `(group => group && [group.querySelector('.memory-triage-toggle').textContent, group.querySelector('.memory-triage-count').textContent,
  group.querySelector('.memory-triage-all')?.textContent, group.querySelector('.memory-triage-accept')?.textContent, group.querySelector('.memory-triage-accept')?.disabled].join('|'))(document.querySelector(${JSON.stringify(group)}))`;
// The host holds hundreds of memories, of memories that wait or of proposals, and the page reads it again.
const seeded = async (page: Page, counts: Record<string, number>, memories: number) => {
  await page.until(`window.memoryFixture`, "the fixture");
  await page.evaluate(`memoryFixture.seed(${JSON.stringify(counts)}); memoryFixture.focus('memories'); memoryFixture.reload(); true`);
  await page.until(`${panel} === 'memories' && document.querySelectorAll(${JSON.stringify(rows)}).length === ${memories}`, "the Memories tab with the seeded memories");
};
// The page opens on its settings: the memories are its second tab.
const ready = async (page: Page) => {
  await page.until(`document.querySelector(${JSON.stringify(pageTab("memories"))})`, "the tabs of the page");
  if (await page.evaluate(panel) !== "memories") await page.click(pageTab("memories"));
  await page.until(`${panel} === 'memories' && document.querySelectorAll(${JSON.stringify(rows)}).length === 4`, "the Memories tab with its memories");
};
const openSettings = async (page: Page) => { await page.click(pageTab("settings")); await page.until(`${panel} === 'settings' && document.querySelector('#settings-memory-enabled')`, "the Settings tab"); };
// Selects a memory of the list: its row becomes the one shown beside the list.
const select = async (page: Page, id: string) => { await page.click(row(id)); await page.until(`${detail}?.dataset.memoryDetail === ${JSON.stringify(id)}`, `the memory ${id} shown`); };
// No part of the page is wider than the page.
const overflow = `[...document.querySelectorAll('.memory-settings, .memory-settings .bp6-card, .memory-detail')].filter(card => card.scrollWidth > card.clientWidth + 1).map(card => card.className)`;

test("the Memory page has two tabs: its settings first, which a setting of the search opens, then the memories with the one selected shown whole", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    // The page opens on its settings; the tabs, as those of Settings > Models, say what each holds in a few words, and the second counts what waits.
    await page.until(`${panel} === 'settings' && document.querySelector('#settings-memory-enabled')`, "the page, on its settings");
    assert.equal(await page.evaluate(`document.querySelector('.memory-settings h1').textContent`), "Memory");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.memory-page-tabs [role=tab]')].map(tab => [tab.querySelector('.space-section-tab-title').textContent,
      tab.querySelector('.space-section-tab-status').textContent, tab.getAttribute('aria-selected')].join('|'))`), ["Settings|Read & learn|true", "Memories4|4 · 4 to review|false"]);
    assert.equal(await page.evaluate(`document.querySelector('.memory-review-count').textContent`), "4", "two memories and two proposals wait");
    assert.equal(await page.evaluate(`document.querySelector('.memory-explorer')`), null, "the memories are on their own tab");
    // The scope bar names the current project and clarifies that settings are global while memories & index apply to the selected project.
    assert.equal(await page.evaluate(`document.querySelector('#settings-memory-project').value`), "project-1");
    assert.deepEqual(await page.evaluate(`[...document.querySelector('#settings-memory-project').options].map(option => option.value + '=' + option.textContent)`),
      ["=No project (Space & User only)", "project-1=app (current)", "project-2=other"]);
    assert.equal(await page.evaluate(`document.querySelector('.memory-scope-space').textContent`), "Personal");
    assert.equal(await page.evaluate(`document.querySelector('.memory-scope-summary').textContent`),
      "Settings apply globally. Project memories and index usage below are for app.");
    assert.equal(await page.evaluate(`document.querySelector('.memory-budget .settings-field-label').textContent`), "Index given to sessions of app");

    await ready(page);
    assert.equal(await page.evaluate(`!!document.querySelector('#settings-memory-enabled')`), false, "one tab is shown at a time");
    assert.equal(await page.evaluate(`document.querySelector('.memory-explorer-project').textContent`), "app");
    // Where the memories are: the folders, including the inspected project's memory folder, with what is not there yet said.
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.settings-file-location')].map(row => row.querySelector('code').textContent + (row.dataset.missing ? ' (missing)' : ''))`),
      ["C:\\Users\\dev\\.alta\\memory", "C:\\Users\\dev\\.alta\\memory\\user (missing)", "C:\\Users\\dev\\.alta\\memory\\projects\\project-1"]);

    // Switching projects inside Settings > Memory reloads overview, list, and project folder without changing the workspace project.
    await page.evaluate(set("#settings-memory-project", "project-2", "HTMLSelectElement"));
    await page.until(`${calls("overview")}.at(-1).projectId === 'project-2' && document.querySelector('.memory-explorer-project')?.textContent === 'other'`, "switched to project-2");
    assert.equal(await page.evaluate(`document.querySelector('.memory-scope-summary').textContent`),
      "Settings apply globally. Project memories and index usage below are for other.");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.settings-file-location')].map(row => row.querySelector('code').textContent)`),
      ["C:\\Users\\dev\\.alta\\memory", "C:\\Users\\dev\\.alta\\memory\\user", "C:\\Users\\dev\\.alta\\memory\\projects\\project-2"]);
    // Choosing no project inspects Space & User memories only and hides the project folder.
    await page.evaluate(set("#settings-memory-project", "", "HTMLSelectElement"));
    await page.until(`${calls("overview")}.at(-1).projectId === null && !document.querySelector('.memory-explorer-project')`, "switched to no project");
    assert.equal(await page.evaluate(`document.querySelector('.memory-scope-summary').textContent`),
      "Settings apply globally. Choose a project to view its project memories.");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.settings-file-location')].map(row => row.querySelector('code').textContent)`),
      ["C:\\Users\\dev\\.alta\\memory", "C:\\Users\\dev\\.alta\\memory\\user"]);
    // While another project's overview is still loading, stale pending items from the previous project are hidden synchronously so they cannot be acted on against the new project,
    // and if a project's overview fails, the project picker remains usable to switch back.
    await page.evaluate(set("#settings-memory-project", "project-1", "HTMLSelectElement"));
    await page.until(`${calls("overview")}.at(-1).projectId === 'project-1' && document.querySelector('.memory-explorer-project')?.textContent === 'app'`, "back to project-1");
    await page.click(".memory-pending-review");
    await page.until(`document.querySelectorAll('.memory-pending .memory-triage-list > li').length === 2`, "pending queue open on project-1");
    await page.evaluate(`memoryFixture.held.overviewDelay = 400; memoryFixture.held.failOverviewProjectId = 'project-2'; true`);
    await page.evaluate(set("#settings-memory-project", "project-2", "HTMLSelectElement"));
    assert.equal(await page.evaluate(`document.querySelector('.memory-pending')`), null, "stale pending banner hides synchronously on project switch");
    assert.equal(await page.evaluate(`document.querySelector('#settings-memory-project').disabled`), false, "project picker remains enabled while loading");
    await page.until(`document.querySelector('.memory-settings .bp6-non-ideal-state') && !document.querySelector('.memory-settings .bp6-spinner')`, "failed overview state for project-2");
    assert.equal(await page.evaluate(`document.querySelector('#settings-memory-project').disabled`), false, "project picker stays usable when overview fails");
    await page.evaluate(`memoryFixture.held.overviewDelay = 0; memoryFixture.held.failOverviewProjectId = null; true`);
    await page.evaluate(set("#settings-memory-project", "project-1", "HTMLSelectElement"));
    await page.until(`${calls("overview")}.at(-1).projectId === 'project-1' && document.querySelector('.memory-explorer-project')?.textContent === 'app'`, "recovered back to project-1");

    // The memories in use, each with its type; the first is shown whole beside the list.
    assert.deepEqual(await page.evaluate(names), ["Staging DB reset needs --seed-minimal", "Release train leaves on Thursdays", "Prefers terse answers", "Latency dashboards"]);
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.memory-explorer .memory-row')].map(row => [row.dataset.memoryScope, row.querySelector('.memory-type').textContent,
      row.querySelector('.memory-row-scope').textContent, !!row.querySelector('.memory-row-promoted'), row.getAttribute('aria-current')].join('|'))`),
    ["project|Feedback|Project|false|true", "project|Project fact|Project|false|", "user|Preference|User|false|", "space|Reference|Space|true|"]);
    assert.deepEqual(await page.evaluate(`[${detail}.dataset.memoryDetail, ${detail}.querySelector('h3').textContent, [...${detail}.querySelectorAll('.memory-detail-tags .bp6-tag')].map(tag => tag.textContent).join('|'),
      ${detail}.querySelector('.memory-detail-description').textContent, [...${detail}.querySelectorAll('.memory-detail-actions button')].map(button => button.textContent || button.getAttribute('aria-label')).join('|')]`),
    ["feedback-seed-minimal-a1b2", "Staging DB reset needs --seed-minimal", "Feedback|Project|Written by you", "Run reset-db.ps1 with --seed-minimal to avoid the 12-minute fixtures.",
      "Edit|Promote…|Move Staging DB reset needs --seed-minimal to the Trash"]);
    // Its text is read as Markdown, or as the source its file holds.
    assert.equal(await page.evaluate(`${detail}.querySelector('.memory-detail-body').dataset.view + '|' + ${detail}.querySelector('.memory-detail-body code')?.textContent + '|' + ${detail}.querySelectorAll('.memory-detail-body p').length`),
      "read|--seed-minimal|2");
    await page.clickText(".memory-detail-toolbar button", "Source");
    await page.until(`${detail}.querySelector('.memory-detail-body > pre')?.textContent.startsWith('Pass \`--seed-minimal\` when')`, "the source of the memory");
    assert.deepEqual(await page.evaluate(`[...${detail}.querySelectorAll('.memory-detail-facts > div')].map(fact => fact.querySelector('dt').textContent + '=' + (fact.querySelector('time')?.dateTime ?? fact.querySelector('dd').textContent))`),
      ["Id=feedback-seed-minimal-a1b2", "Created=2026-12-01T10:00:00.000Z", "Changed=2026-12-05T08:30:00.000Z"]);
    // Another row shows another memory: who saved it, where it was promoted, the sessions it was learned in.
    await select(page, "project-release-train-c3d4");
    assert.equal(await page.evaluate(`${detail}.querySelector('.memory-origin').textContent + '|' + [...${detail}.querySelectorAll('.memory-detail-facts dt')].at(-1).textContent + '=' + [...${detail}.querySelectorAll('.memory-detail-facts dd')].at(-1).textContent`),
      "Saved by an agent|Learned in=1 session");
    await select(page, "reference-dashboards-g7h8");
    assert.equal(await page.evaluate(`${detail}.querySelector('.memory-promoted').title`), "Promoted to AGENTS.md");
    // Down moves to the next memory, as in a list.
    await select(page, "feedback-seed-minimal-a1b2");
    await page.key("ArrowDown", 40);
    await page.until(`${detail}.dataset.memoryDetail === 'project-release-train-c3d4' && document.activeElement?.dataset.memoryId === 'project-release-train-c3d4'`, "the next memory");

    // A scope, a type and a search narrow the list; the host is asked for each.
    await page.clickText(".memory-scopes button", "Project");
    await page.until(`document.querySelectorAll(${JSON.stringify(rows)}).length === 2`, "the memories of the project");
    assert.equal(await page.evaluate(`document.querySelector('.memory-row-scope')`), null, "one scope needs no scope on its rows");
    await page.clickText(".memory-type-pill", "Project fact");
    await page.until(`document.querySelectorAll(${JSON.stringify(rows)}).length === 1`, "the project facts");
    assert.deepEqual(await page.evaluate(names), ["Release train leaves on Thursdays"]);
    await page.clickText(".memory-type-pill", "All types");
    await page.clickText(".memory-scopes button", "All");
    await page.evaluate(set(".memory-search input", "grafana"));
    await page.until(`document.querySelectorAll(${JSON.stringify(rows)}).length === 1 && ${names}[0] === 'Latency dashboards' && ${detail}.dataset.memoryDetail === 'reference-dashboards-g7h8'`, "the search, and what it found shown");
    assert.deepEqual(await page.evaluate(`${calls("list")}.at(-1)`), { expectedEpoch: "epoch", spaceId: "personal", projectId: "project-1", scope: null, type: null, bucket: "active", query: "grafana" });
    await page.evaluate(set(".memory-search input", "zzz"));
    await page.until(`document.querySelector('.memory-explorer .memory-empty')?.textContent === 'No memory matches.' && !${detail}`, "an empty search");
    await page.evaluate(set(".memory-search input", ""));
    await ready(page);

    // The Settings tab: the meter of the index, and a switch and a number saved at once, whole (the host keeps one table).
    await openSettings(page);
    assert.equal(await page.evaluate(`document.querySelector('.memory-explorer')`), null, "one tab is shown at a time");
    assert.equal(await page.evaluate(`document.querySelector('.memory-budget-numbers').textContent`), "8 / 60 lines · 1 KiB / 6 KiB");
    assert.equal(await page.evaluate(`document.querySelector('.memory-budget').dataset.state`), "ok");
    await page.click("#settings-memory-auto-recall");
    await page.until(`${calls("saveSettings")}.length === 1 && document.querySelector('#settings-memory-auto-recall').checked`, "the save of auto-recall");
    assert.equal(await page.evaluate(`${calls("saveSettings")}[0].settings.autoRecall`), true);
    assert.equal(await page.evaluate(`document.querySelector('#settings-memory-recall-items').disabled`), false, "its limit follows the switch");
    await page.evaluate(set("#settings-memory-mode", "read_only", "HTMLSelectElement"));
    await page.until(`${calls("saveSettings")}.length === 2 && document.querySelector(${JSON.stringify(pageTab("settings"))}).querySelector('.space-section-tab-status').textContent === 'Read only'`, "the save of the mode, which the tab says");
    assert.equal(await page.evaluate(`${calls("saveSettings")}[1].settings.defaultSessionMode + '|' + ${calls("saveSettings")}[1].settings.autoRecall`), "read_only|true");
    // A number out of its bounds is not saved: the field goes back to what is saved.
    await page.evaluate(set("#settings-memory-index-lines", "5"));
    await page.evaluate(`document.querySelector('#settings-memory-index-lines').dispatchEvent(new FocusEvent('focusout', { bubbles: true }))`);
    await page.until(`document.querySelector('#settings-memory-index-lines').value === '60'`, "the refused number");
    await page.evaluate(set("#settings-memory-index-lines", "120"));
    await page.evaluate(`document.querySelector('#settings-memory-index-lines').dispatchEvent(new FocusEvent('focusout', { bubbles: true }))`);
    await page.until(`${calls("saveSettings")}.length === 3 && document.querySelector('.memory-budget-numbers').textContent.startsWith('8 / 120 lines')`, "the save of the limit, and the meter after it");
    assert.equal(await page.evaluate(`${calls("saveSettings")}[2].settings.indexMaxLines`), 120);
    // The page stays on its tab while it reads again after a save.
    assert.equal(await page.evaluate(panel), "settings");

    // Left and Right move between the tabs; a link or the search of Settings opens the tab of what it names.
    await page.evaluate(`document.querySelector(${JSON.stringify(pageTab("settings"))}).focus()`);
    await page.key("ArrowRight", 39);
    await page.until(`${panel} === 'memories' && document.activeElement?.dataset.memoryPageTab === 'memories'`, "the Memories tab by the keyboard");
    await page.evaluate(`memoryFixture.focus('settings')`);
    await page.until(`${panel} === 'settings' && document.querySelector('[data-setting="memory.auto_extract"]')`, "the Settings tab, with the setting a search result names");
    await page.evaluate(`memoryFixture.focus('memories')`);
    await page.until(`${panel} === 'memories' && document.querySelector('[data-setting="memory.memories"]') && document.querySelector('[data-setting="memory.hygiene"]')`, "the Memories tab, by a link");

    // Off, the page says so above both tabs, and the other settings wait.
    await openSettings(page);
    await page.click("#settings-memory-enabled");
    await page.until(`document.querySelector('.memory-disabled')?.dataset.reasons === 'global' && document.querySelector('#settings-memory-mode').disabled`, "memory off");
    assert.equal(await page.evaluate(`document.querySelector(${JSON.stringify(pageTab("settings"))}).querySelector('.space-section-tab-status').textContent`), "Off");
    await page.evaluate(`memoryFixture.held.settings.enabled = true; memoryFixture.held.spaceEnabled = false; memoryFixture.held.projectDisabled = true; memoryFixture.focus('memories'); memoryFixture.reload()`);
    await page.until(`document.querySelector('.memory-disabled')?.dataset.reasons === 'space project' && ${panel} === 'memories'`, "memory off in the space and the project");
    assert.match(await page.evaluate(`document.querySelector('.memory-disabled').textContent`) as string, /^Memory is off in this space and in the selected project/);
    assert.equal(await page.evaluate(`document.querySelector('.memory-hygiene-run').disabled`), true);
    assert.deepEqual(await page.evaluate(overflow), []);
    assert.deepEqual(page.problems, []);
  }, options);
});

test("what waits for a review is accepted or rejected, a deleted memory goes to the Trash and comes back", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await ready(page);
    // The banner counts what waits, above the memories, and how many of each tier; its queue opens on Review.
    assert.equal(await page.evaluate(`document.querySelector('.memory-pending-title strong').textContent + '|' + document.querySelector('.memory-pending-count').textContent`), "2 memories wait for your review|2");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.memory-pending-tier')].map(tag => tag.dataset.reviewTier + '=' + tag.textContent)`),
      ["routine=Ready to accept · 1", "needs_review=Needs individual review · 1"]);
    assert.equal(await page.evaluate(`document.querySelector('.memory-panel > :first-child').classList.contains('memory-pending')`), true);
    assert.equal(await page.evaluate(`document.querySelectorAll('.memory-pending .memory-triage').length`), 0);
    await page.click(".memory-pending-review");
    await page.until(`document.querySelectorAll('.memory-pending .memory-triage-list > li').length === 2`, "the queue");
    // Two tiers: the routine one, whose rows are checked and accepted by one button, and the one read row by row, which says why.
    assert.equal(await page.evaluate(tierHeading(tier(".memory-pending", "routine"))), "Ready to accept|1|1 of 1 selected|Accept all routine (1)|false");
    assert.equal(await page.evaluate(tierHeading(tier(".memory-pending", "needs_review"))), "Needs individual review|1|0 of 1 selected|Accept selected (0)|true");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.memory-pending .memory-triage-list > li')].map(row => [row.dataset.reviewTier, row.querySelector('.memory-item-name').textContent,
      row.querySelector('.memory-origin').textContent, row.querySelector('.memory-check input').checked, row.querySelector('.memory-review-reason')?.textContent ?? ''].join('|'))`),
    ["routine|Integration tests need a real database|Extracted|true|", "needs_review|Vendor API key rotates monthly|Saved by an agent|false|Session accessed external web/MCP/browser context; validate individually."]);
    // What a memory that waits says is one click away, before it is accepted; a routine one says there why it is routine.
    await page.click(".memory-pending .memory-triage-list > li .memory-item-toggle");
    await page.until(`document.querySelector('.memory-pending .memory-item-body pre')?.textContent === 'Text of feedback-extracted-i9j0.'`, "the text of the memory that waits");
    assert.equal(await page.evaluate(`document.querySelector('.memory-pending .memory-routine-reason').textContent`), "Additive project note from a clean session.");

    // Accept all routine: the host is told to refuse what is not routine; the memory becomes one of the user's, and the tab counts one less.
    await page.click(`${tier(".memory-pending", "routine")} .memory-triage-accept`);
    await page.until(`document.querySelectorAll('.memory-pending .memory-triage-list > li').length === 1 && ${names}.includes('Integration tests need a real database')`, "the accepted memory");
    assert.deepEqual(await page.evaluate(calls("acceptPendingBatch")), [{ expectedEpoch: "epoch", spaceId: "personal", projectId: "project-1", items: [{ scope: "project", id: "feedback-extracted-i9j0", expectedRevision: "rev-feedback-extracted-i9j0" }], routineOnly: true }]);
    assert.equal(await page.evaluate(`document.querySelector('.memory-settings [role=status].bp6-callout')?.textContent`), "The memory was accepted.");
    assert.equal(await page.evaluate(`document.querySelector(${JSON.stringify(row("feedback-extracted-i9j0"))}).dataset.memoryOrigin + '|' + document.querySelector('.memory-review-count').textContent`), "user|3");
    assert.equal(await page.evaluate(`document.querySelector(${JSON.stringify(tier(".memory-pending", "routine"))})`), null, "an empty tier is not drawn");
    // Reject, on the row of the memory that is read by itself: it is deleted, and the banner goes with the last one.
    await page.clickText(`${tier(".memory-pending", "needs_review")} .memory-item-actions button`, "Reject");
    await page.until(`!document.querySelector('.memory-pending')`, "the banner gone");
    assert.deepEqual(await page.evaluate(`${calls("rejectPending")}.map(request => request.id)`), ["project-tainted-k1l2"]);
    assert.equal(await page.evaluate(`${names}.includes('Vendor API key rotates monthly')`), false);

    // Delete, from the memory shown, moves it to the Trash, where Restore brings it back.
    await select(page, "user-terse-answers-e5f6");
    await page.click(".memory-detail .memory-delete");
    await page.until(`!document.querySelector(${JSON.stringify(row("user-terse-answers-e5f6"))}) && [...document.querySelectorAll('.memory-scopes button')].some(button => button.textContent === 'Trash (2)')`, "the memory in the Trash");
    assert.deepEqual(await page.evaluate(`${calls("delete")}.at(-1)`), { expectedEpoch: "epoch", spaceId: "personal", projectId: "project-1", scope: "user", id: "user-terse-answers-e5f6", expectedRevision: null });
    await page.clickText(".memory-scopes button", "Trash (2)");
    await page.until(`${names}.length === 2 && document.querySelector('.memory-browser').dataset.memoryList === 'trash'`, "the Trash");
    assert.deepEqual(await page.evaluate(names), ["Prefers terse answers", "Old habit"]);
    assert.deepEqual(await page.evaluate(`[${detail}.dataset.memoryBucket, [...${detail}.querySelectorAll('.memory-detail-actions button')].map(button => button.textContent).join('|')]`), ["trash", "Restore"]);
    assert.equal(await page.evaluate(`[...document.querySelectorAll('.memory-explorer-heading button')].find(button => button.textContent === 'New memory').disabled`), true);
    await page.click(".memory-detail .memory-restore");
    await page.until(`${names}.length === 1 && [...document.querySelectorAll('.memory-scopes button')].some(button => button.textContent === 'Trash (1)')`, "the restored memory left the Trash");
    assert.deepEqual(await page.evaluate(`${calls("restore")}.at(-1)`), { expectedEpoch: "epoch", spaceId: "personal", projectId: "project-1", scope: "user", id: "user-terse-answers-e5f6", expectedRevision: null });
    await page.clickText(".memory-scopes button", "User");
    await page.until(`${names}.join() === 'Prefers terse answers'`, "the memory back in its scope");
    assert.deepEqual(page.problems, []);
  }, options);
});

test("a memory is written and edited in its form, which says why a secret was refused", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await ready(page);
    await page.clickText(".memory-explorer-heading button", "New memory");
    await page.until(`document.querySelector('.memory-editor #memory-editor-name') && document.querySelector('.memory-editor-surface .cm-content')`, "the form with the Markdown editor");
    assert.equal(await page.evaluate(`document.querySelector('.memory-editor .app-window-titlebar h2').textContent.trim()`), "New memory");
    assert.equal(await page.evaluate(`document.querySelector('.memory-editor-surface').dataset.editorMode`), "markdown", "Markdown editor is the default");
    assert.equal(await page.evaluate(`document.querySelector('#memory-editor-scope').value + '|' + document.querySelector('#memory-editor-type').value + '|' + document.querySelector('.memory-editor-save').disabled`), "project|feedback|true");
    // The dialog is a resizable AppWindow whose Larger button expands it and grows the editor surface itself.
    const before = await page.evaluate<{ width: number; height: number; surfaceHeight: number }>(`(() => { const r = document.querySelector('.memory-editor .app-window').getBoundingClientRect(); const s = document.querySelector('.memory-editor-surface').getBoundingClientRect(); return { width: r.width, height: r.height, surfaceHeight: s.height }; })()`);
    await page.click(`.memory-editor .app-window-size button[aria-label="Larger"]`);
    await page.until(`document.querySelector('.memory-editor .app-window').getBoundingClientRect().width > ${before.width} && document.querySelector('.memory-editor-surface').getBoundingClientRect().height > ${before.surfaceHeight}`, "the expanded memory editor window and editor surface");

    await page.evaluate(set("#memory-editor-name", "Deploy key"));
    await page.evaluate(set("#memory-editor-description", "How the deploy job signs in."));
    await page.click(".memory-editor-surface .cm-content");
    await page.type("token = ghp_0123456789abcdefghijklmnopqrstuvwxyz");
    await page.until(`!document.querySelector('.memory-editor-save').disabled`, "save enabled after typing in Markdown editor");
    // Pressing Escape inside a nested dialog (Equation editor) closes only that child dialog, preserving the memory form and text.
    await page.click(`.memory-editor .ca-md-toolbar button[aria-label="Insert equation"]`);
    await page.until(`document.querySelectorAll('dialog[open]').length === 2`, "the nested equation editor dialog");
    await page.key("Escape", 27);
    await page.until(`document.querySelectorAll('dialog[open]').length === 1 && document.querySelector('.memory-editor #memory-editor-name')?.value === 'Deploy key'`, "only the nested dialog closed on Escape");
    assert.match(await page.evaluate(`document.querySelector('.memory-editor-surface .cm-content').textContent`) as string, /ghp_0123456789abcdefghijklmnopqrstuvwxyz/);
    await page.evaluate(set("#memory-editor-type", "reference", "HTMLSelectElement"));
    // The host refuses a secret: the form says so, names the rule the host gave, and keeps what was typed.
    await page.evaluate(`memoryFixture.held.saveRefusal = { status: 'secret_detected', errorMessage: 'Rule github-pat matched.' }`);
    await page.click(".memory-editor-save");
    await page.until(`document.querySelector('.memory-editor-failure')`, "the refusal");
    assert.equal(await page.evaluate(`document.querySelector('.memory-editor-failure').dataset.secret + '|' + document.querySelector('.memory-editor-failure strong').textContent + '|' + document.querySelector('.memory-editor-failure .config-editor-diagnostic').textContent`),
      "true|This looks like a secret, so it was not saved.|Rule github-pat matched.");
    assert.equal(await page.evaluate(`document.querySelector('.memory-editor-failure').textContent.includes('ghp_')`), false, "the secret is not repeated");
    assert.equal(await page.evaluate(`document.querySelector('#memory-editor-name').value`), "Deploy key");
    // Switching to the Code editor preserves the existing text before replacing it and saving via Ctrl+S.
    await page.clickText(".memory-editor-mode button", "Code");
    await page.until(`document.querySelector('.memory-editor-surface')?.dataset.editorMode === 'code' && document.querySelector('.memory-editor-surface .monaco-editor .view-lines')?.textContent?.includes('ghp_0123456789abcdefghijklmnopqrstuvwxyz')`, "the Monaco code editor with preserved text");
    await page.evaluate(`memoryFixture.held.saveRefusal = null`);
    await page.click(".memory-editor-surface .monaco-editor .view-lines");
    await page.command("Input.dispatchKeyEvent", { type: "keyDown", key: "a", code: "KeyA", windowsVirtualKeyCode: 65, modifiers: primaryModifier });
    await page.command("Input.dispatchKeyEvent", { type: "keyUp", key: "a", code: "KeyA", windowsVirtualKeyCode: 65, modifiers: primaryModifier });
    await page.type("The deploy job signs in with the key of the vault entry `deploy`.");
    await page.command("Input.dispatchKeyEvent", { type: "keyDown", key: "s", code: "KeyS", windowsVirtualKeyCode: 83, modifiers: primaryModifier });
    await page.command("Input.dispatchKeyEvent", { type: "keyUp", key: "s", code: "KeyS", windowsVirtualKeyCode: 83, modifiers: primaryModifier });
    await page.until(`!document.querySelector('.memory-editor') && ${names}[0] === 'Deploy key'`, "the saved memory");
    assert.deepEqual(await page.evaluate(`${calls("save")}.at(-1)`), { expectedEpoch: "epoch", spaceId: "personal", projectId: "project-1", scope: "project", type: "reference", name: "Deploy key",
      description: "How the deploy job signs in.", body: "The deploy job signs in with the key of the vault entry `deploy`.", id: null, expectedRevision: null });

    // Editing the memory shown sends the id and the revision the form was opened with; the scope stays, and focus lands in the Markdown editor body.
    await select(page, "project-release-train-c3d4");
    await page.click(".memory-detail .memory-edit");
    await page.until(`document.querySelector('#memory-editor-name')?.value === 'Release train leaves on Thursdays' && document.querySelector('.memory-editor-surface .cm-content')`, "the form of the memory");
    assert.equal(await page.evaluate(`document.querySelector('#memory-editor-scope').disabled`), true);
    await page.until(`document.activeElement?.closest('.memory-editor-surface .cm-content') !== null`, "Markdown editor focused when editing existing memory");
    await page.evaluate(set("#memory-editor-name", "Release train leaves on Fridays"));
    await page.click(".memory-editor-save");
    await page.until(`!document.querySelector('.memory-editor') && ${detail}.querySelector('h3').textContent === 'Release train leaves on Fridays'`, "the edited memory, still the one shown");
    assert.equal(await page.evaluate(`(request => request.id + '|' + request.expectedRevision + '|' + request.scope)(${calls("save")}.at(-1))`), "project-release-train-c3d4|rev-project-release-train-c3d4|project");
    assert.deepEqual(page.problems, []);
  }, options);
});

test("a promotion previews the change of the file it writes and applies it for the revisions it showed", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await ready(page);
    await select(page, "feedback-seed-minimal-a1b2");
    await page.click(".memory-detail .memory-promote-open");
    await page.until(`document.querySelector('.memory-promote-preview')?.dataset.state === 'ready'`, "the preview");
    assert.deepEqual(await page.evaluate(`[...document.querySelector('#memory-promote-target').options].map(option => option.value + '=' + option.textContent)`),
      ["agents=AGENTS.md", "claude=CLAUDE.md", "alta-rule=.alta/rules/feedback-seed-minimal-a1b2.md", "claude-rule=.claude/rules/feedback-seed-minimal-a1b2.md"]);
    // The file, the hash it has now, and the lines the promotion adds and removes.
    assert.equal(await page.evaluate(`document.querySelector('.memory-promote-file code').textContent + '|' + document.querySelector('.memory-promote-hash').textContent`), "AGENTS.md|9f2c4e6a8b");
    const diffText = await page.evaluate<string>(`document.querySelector('.memory-promote-preview .diff-preview').textContent`);
    assert.ok(diffText.includes("Old rule, kept.") && diffText.includes("Staging DB reset needs --seed-minimal") && diffText.includes("Pass --seed-minimal."), diffText);
    assert.equal(await page.evaluate(`document.querySelectorAll('.memory-promote-preview .diff-preview [class*="added"], .memory-promote-preview .diff-preview [data-kind="added"]').length > 0`), true, "the added lines are marked");
    assert.equal(await page.evaluate(`document.querySelector('#memory-promote-paths')`), null, "a whole file has no paths");

    // A rule takes the paths it applies to, and is previewed again with them.
    await page.evaluate(set("#memory-promote-target", "alta-rule", "HTMLSelectElement"));
    await page.until(`document.querySelector('#memory-promote-paths') && document.querySelector('.memory-promote-file code')?.textContent === '.alta/rules/feedback-seed-minimal-a1b2.md'`, "the rule file");
    assert.equal(await page.evaluate(`document.querySelector('.memory-promote-hash').textContent`), "New file");
    // Paths that are being typed leave nothing to apply at once, before the preview of them is asked: the one shown is of other paths.
    const typing = (text: string) => `(async () => { const asked = ${calls("previewPromotion")}.length; ${set("#memory-promote-paths", text)};
      await new Promise(resolve => requestAnimationFrame(resolve));
      return [document.querySelector('.memory-promote-preview').dataset.state, document.querySelector('.memory-promote-apply').disabled, ${calls("previewPromotion")}.length - asked].join('|'); })()`;
    assert.equal(await page.evaluate(typing("scripts/**/*.ps1")), "loading|true|0");
    await page.until(`${calls("previewPromotion")}.at(-1).rulePaths === 'scripts/**/*.ps1' && document.querySelector('.memory-promote-preview').dataset.state === 'ready'`, "the preview with the paths");
    assert.equal(await page.evaluate(`document.querySelector('.memory-promote-apply').disabled`), false);
    // The same paths typed another way are the paths previewed: Apply stays, and nothing is asked again.
    assert.equal(await page.evaluate(typing(" scripts/**/*.ps1 , ")), "ready|false|0");
    assert.equal(await page.evaluate(typing("scripts/**/*.ps1, docs/**")), "loading|true|0");
    await page.until(`${calls("previewPromotion")}.at(-1).rulePaths === 'scripts/**/*.ps1, docs/**' && document.querySelector('.memory-promote-preview').dataset.state === 'ready'`, "the preview of both patterns");
    // A file that is there without a hash of its own is not a new file.
    await page.evaluate(set("#memory-promote-target", "claude", "HTMLSelectElement"));
    await page.until(`document.querySelector('.memory-promote-preview')?.dataset.state === 'ready' && document.querySelector('.memory-promote-file code').textContent === 'CLAUDE.md'`, "the preview of CLAUDE.md");
    assert.equal(await page.evaluate(`document.querySelector('.memory-promote-hash')`), null);
    await page.evaluate(set("#memory-promote-target", "agents", "HTMLSelectElement"));
    await page.until(`document.querySelector('.memory-promote-preview')?.dataset.state === 'ready' && document.querySelector('.memory-promote-file code').textContent === 'AGENTS.md'`, "the preview of AGENTS.md again");

    // The file changed since the preview: the host refuses, the form says why and previews again.
    await page.evaluate(`memoryFixture.held.promotion.stale = true`);
    await page.click(".memory-promote-apply");
    await page.until(`document.querySelector('.memory-promote-failure') && document.querySelector('.memory-promote-hash')?.textContent === '0a1b2c3d4e'`, "the refusal, and the new preview");
    assert.equal(await page.evaluate(`document.querySelector('.memory-promote-failure').textContent`), "The promotion was not applied.AGENTS.md changed since the preview.");
    // Apply names the memory and the file as they were previewed.
    await page.click(".memory-promote-apply");
    await page.until(`!document.querySelector('.memory-promote')`, "the promotion applied");
    assert.deepEqual(await page.evaluate(`${calls("applyPromotion")}.at(-1)`), { expectedEpoch: "epoch", spaceId: "personal", projectId: "project-1", scope: "project", id: "feedback-seed-minimal-a1b2",
      target: "agents", rulePaths: null, moveLocalToTrash: true, expectedSourceRevision: "rev-feedback-seed-minimal-a1b2", expectedTargetHashBefore: "0a1b2c3d4e5f6a7b8c9d" });
    await page.until(`!document.querySelector(${JSON.stringify(row("feedback-seed-minimal-a1b2"))}) && document.querySelector('.memory-settings [role=status].bp6-callout')`, "the memory left the list");
    assert.equal(await page.evaluate(`document.querySelector('.memory-settings [role=status].bp6-callout').textContent`), "Promoted to AGENTS.md. The memory is in the Trash; review the change before you commit it.");
    assert.deepEqual(await page.evaluate(`memoryFixture.state.promoted`), ["AGENTS.md"]);
    // The list shows another memory in its place.
    assert.equal(await page.evaluate(`${detail}.dataset.memoryDetail`), "project-release-train-c3d4");
    assert.deepEqual(page.problems, []);
  }, options);
});

test("a hygiene check makes proposals that are accepted or rejected, and the import from Claude Code is previewed first", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await ready(page);
    // Under the memories: the proposals that wait, with their kind, what they concern, why, and the text they propose.
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.memory-maintenance > *')].map(card => card.querySelector('h2').textContent)`), ["Hygiene", "Import from Claude Code"]);
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.memory-proposal')].map(row => [row.dataset.reviewTier, row.dataset.proposalKind, row.querySelector('.memory-proposal-kind').textContent,
      row.querySelector('.memory-proposal-rationale').textContent, [...row.querySelectorAll('.memory-proposal-targets code')].map(code => code.textContent).join('+'),
      row.querySelector('.memory-proposal-text pre')?.textContent ?? '', row.querySelector('.memory-review-reason')?.textContent ?? ''].join('|'))`),
    ["routine|merge|Merge|They are read together.|project-release-train-c3d4+project-release-branch-o5p6|Cut the branch on Wednesday; release on Thursdays.|",
      "needs_review|archive_stale|Archive a stale memory|Not confirmed in six months.|user-terse-answers-e5f6||Moves memory to Trash; verify it is no longer needed."]);
    // The routine cleanups are checked and applied by one button; the others say why they are read one by one. The text a proposal would write is one click away.
    assert.equal(await page.evaluate(tierHeading(tier(".memory-hygiene", "routine"))), "Routine cleanups|1|1 of 1 selected|Apply all routine (1)|false");
    assert.equal(await page.evaluate(tierHeading(tier(".memory-hygiene", "needs_review"))), "Needs individual review|1|0 of 1 selected|Accept selected (0)|true");
    assert.equal(await page.evaluate(`document.querySelector('.memory-proposal-text').open + '|' + document.querySelector('.memory-proposal-text summary').textContent`), "false|Proposed textProject fact");
    await page.clickText(`.memory-proposal[data-proposal-id="proposal-merge"] button`, "Accept");
    await page.until(`document.querySelectorAll('.memory-proposal').length === 1 && document.querySelector('.memory-review-count').textContent === '3'`, "the accepted proposal, and the count of the tab");
    assert.deepEqual(await page.evaluate(calls("acceptProposal")), [{ expectedEpoch: "epoch", spaceId: "personal", projectId: "project-1", scope: "project", proposalId: "proposal-merge" }]);
    await page.clickText(`.memory-proposal[data-proposal-id="proposal-stale"] button`, "Reject");
    await page.until(`document.querySelectorAll('.memory-proposal').length === 0 && document.querySelector('.memory-hygiene .memory-empty')?.textContent === 'No proposal waits.'`, "the rejected proposal");
    assert.deepEqual(await page.evaluate(calls("rejectProposal")), [{ expectedEpoch: "epoch", spaceId: "personal", projectId: "project-1", scope: "user", proposalId: "proposal-stale" }]);

    // A check of the scope chosen: what it found is said, and its proposals are listed.
    await page.evaluate(`memoryFixture.held.hygiene = { status: 'ok', proposalsCreated: 1, summary: '1 proposal.' }`);
    await page.evaluate(set(".memory-hygiene-scope select", "space", "HTMLSelectElement"));
    await page.click(".memory-hygiene-run");
    await page.until(`document.querySelectorAll('.memory-proposal').length === 1 && document.querySelector('.memory-settings [role=status].bp6-callout')`, "the proposal of the check");
    assert.deepEqual(await page.evaluate(calls("consolidateNow")), [{ expectedEpoch: "epoch", spaceId: "personal", projectId: "project-1", scope: "space" }]);
    assert.equal(await page.evaluate(`document.querySelector('.memory-settings [role=status].bp6-callout').textContent`), "The hygiene check made 1 proposal.");
    // A check that did not run says why, in the words of the host.
    await page.evaluate(`memoryFixture.held.hygiene = { status: 'daily_cap', proposalsCreated: 0, summary: 'Daily background memory run cap (20) reached.' }`);
    await page.click(".memory-hygiene-run");
    await page.until(`document.querySelector('.memory-settings [role=alert].bp6-callout')`, "the check that did not run");
    assert.equal(await page.evaluate(`document.querySelector('.memory-settings [role=alert].bp6-callout').textContent`), "The hygiene check did not run.Daily background memory run cap (20) reached.");
    // What ran in the background, without the text of any memory.
    await page.evaluate(`document.querySelector('.memory-log').open = true`);
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.memory-log-table > [role=row]:not(.memory-log-head)')].map(row => [...row.querySelectorAll('[role=cell]')].slice(1).map(cell => cell.textContent).join('|'))`),
      ["Hygiene check|project:github.com/acme/app|ok|2 proposals2 proposals created.", "Extraction|project:github.com/acme/app|ok|+11 candidate saved to pending."]);

    // The import: a preview first, with what is new, what is already here and what is refused; then the import of the new ones.
    assert.equal(await page.evaluate(`document.querySelector('.memory-import-apply')`), null);
    await page.click(".memory-import-preview");
    await page.until(`document.querySelector('.memory-import-result')?.dataset.state === 'preview'`, "the preview of the import");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.memory-import-facts > div')].map(fact => fact.querySelector('dt').textContent + '=' + fact.querySelector('dd').textContent)`),
      ["Files found=5", "New=3", "Already here=1", "Refused=1"]);
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.memory-import-rejected li')].map(row => row.textContent)`), ["api_token.md: secret detected (generic-api-key)"]);
    assert.equal(await page.evaluate(`document.querySelector('.memory-import-apply').textContent`), "Import 3 memories");
    assert.equal(await page.evaluate(`${calls("applyClaudeImport")}.length`), 0, "a preview imports nothing");
    await page.click(".memory-import-apply");
    await page.until(`document.querySelector('.memory-import-result')?.dataset.state === 'imported' && ${names}.filter(name => name.startsWith('Imported ')).length === 3`, "the imported memories");
    assert.equal(await page.evaluate(`document.querySelector('.memory-import-facts [data-fact="new"]').textContent`), "Imported3");
    assert.equal(await page.evaluate(`document.querySelector('.memory-settings [role=status].bp6-callout').textContent`), "3 memories were imported.");
    assert.deepEqual(page.problems, []);
  }, options);
});

test("a session chooses its memory mode and forgets what it saved; a note and the receipts of a prompt read in both themes", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await ready(page);
    await page.until(`document.querySelector('#composer-memory-session-1')`, "the memory row of the session");
    assert.equal(await page.evaluate(`document.querySelector('#composer-memory-session-1').value + '|' + (document.querySelector('.composer-memory-note')?.textContent ?? '')`),
      "read_write|");
    await page.evaluate(set("#composer-memory-session-1", "off", "HTMLSelectElement"));
    await page.until(`document.querySelector('.composer-memory').dataset.effective === 'off'`, "the mode of the session");
    assert.deepEqual(await page.evaluate(calls("setSessionMode")), [{ expectedEpoch: "epoch", sessionId: "session-1", mode: "off" }]);
    assert.match(await page.evaluate(`document.querySelector('.composer-memory').textContent`) as string, /What earlier turns read stays in this conversation/);
    // Forget asks first.
    await page.click(".composer-memory-forget");
    await page.until(`[...document.querySelectorAll('.provider-settings-confirm button')].some(button => button.textContent === 'Forget')`, "the question");
    assert.equal(await page.evaluate(`${calls("forgetSession")}.length`), 0);
    await page.clickText(".provider-settings-confirm button", "Forget");
    await page.until(`${calls("forgetSession")}.length === 1`, "the memories forgotten");
    assert.deepEqual(await page.evaluate(`${calls("forgetSession")}[0]`), { expectedEpoch: "epoch", sessionId: "session-1", spaceId: "personal", projectId: "project-1", permanent: null });
    await page.click(".composer-memory-settings");
    // The note of a prompt is a link to the same page.
    assert.equal(await page.evaluate(`document.querySelector('button.memory-note').textContent`), "Memory: Read only2 memories recalled");
    await page.click("button.memory-note");
    assert.equal(await page.evaluate(`memoryFixture.state.opened`), 2);

    // Outside text shows no noisy warning under Read & learn; a sandbox explains its project scope without warning styling.
    await page.evaluate(`Object.assign(memoryFixture.held.session, { requested: 'read_write', effective: 'read_write', tainted: true }); memoryFixture.reload()`);
    await page.until(`document.querySelector('.composer-memory')?.dataset.pendingOnly === 'true'`, "the session that read outside text");
    assert.equal(await page.evaluate(`document.querySelector('.composer-memory').dataset.sandboxed + '|' + (document.querySelector('.composer-memory-note')?.textContent ?? '')`),
      "undefined|");
    await page.evaluate(`Object.assign(memoryFixture.held.session, { tainted: false, sandboxed: true }); memoryFixture.reload()`);
    await page.until(`document.querySelector('.composer-memory')?.dataset.sandboxed === 'true'`, "the sandboxed session");
    assert.equal(await page.evaluate(`(row => [row.dataset.pendingOnly, row.dataset.projectOnly, row.dataset.tainted, row.querySelector('.composer-memory-note').textContent].join('|'))(document.querySelector('.composer-memory'))`),
      "true|true||Sandboxed session: what it wants to remember waits for your review, for its project only.");
    await page.evaluate(`Object.assign(memoryFixture.held.session, { requested: 'read_only', effective: 'read_only' }); memoryFixture.reload()`);
    await page.until(`document.querySelector('.composer-memory')?.dataset.effective === 'read_only' && !document.querySelector('.composer-memory').dataset.pendingOnly`, "the sandboxed session that saves nothing");
    assert.equal(await page.evaluate(`document.querySelector('.composer-memory-note').textContent`), "Sandboxed session: it reads the memories of its project only.");
    await page.evaluate(`Object.assign(memoryFixture.held.session, { sandboxed: false }); true`);

    // A private session: memory is off whatever is chosen, and the row says it.
    await page.evaluate(`Object.assign(memoryFixture.held.session, { requested: 'read_write', effective: 'off', confidential: true }); memoryFixture.reload()`);
    await page.until(`document.querySelector('.composer-memory')?.dataset.confidential === 'true'`, "the private session");
    assert.equal(await page.evaluate(`document.querySelector('#composer-memory-session-1').disabled + '|' + document.querySelector('.composer-memory-note').textContent`),
      "true|Private session: memory is off, whatever is chosen here.");

    // The receipts: what was loaded, left to the provider and blocked; a blocked file opens the list.
    assert.equal(await page.evaluate(`document.querySelector('.prompt-receipts').open`), true);
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.prompt-receipts-counts .bp6-tag')].map(tag => tag.textContent)`), ["1 · Blocked", "1 · Truncated", "1 · Left to the provider", "2 · Loaded"]);
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.prompt-receipt')].map(row => [row.dataset.status, row.querySelector('.prompt-receipt-path').textContent,
      row.querySelector('.prompt-receipt-kind').textContent, row.querySelector('.prompt-receipt-reason').textContent, row.querySelector('.prompt-receipt-size').textContent].join('|'))`),
    ["loaded|AGENTS.md|Project instructions||5 KiB", "delegated|CLAUDE.md|Project instructions|native Claude Code loader|", "loaded|.alta/rules/tests.md|Rule for some paths|src/**/*.test.ts|16 B",
      "blocked|~/secrets/.env|Imported file|protected sensitive file|", "truncated|docs/conventions.md|Imported file|cut to 65536 bytes|64 KiB"]);

    // The list and the memory shown stand side by side; both themes draw them on their own background.
    await ready(page);
    assert.equal(await page.evaluate(`getComputedStyle(document.querySelector('.memory-browser')).gridTemplateColumns.trim().split(/\\s+/).length`), 2);
    const colors = `(() => { const card = getComputedStyle(document.querySelector('.memory-explorer')); const shown = getComputedStyle(document.querySelector('.memory-explorer .memory-detail'));
      const tab = getComputedStyle(document.querySelector('.memory-page-tabs .bp6-active')); return [card.backgroundColor, card.color, shown.backgroundColor, tab.boxShadow].join(' / '); })()`;
    const dark = await page.evaluate<string>(colors);
    await page.evaluate(`document.documentElement.classList.remove('bp6-dark'); true`);
    const light = await page.evaluate<string>(colors);
    assert.notEqual(dark, light, "the page follows the theme");
    // A narrow page puts the memory shown under the list, and keeps every card within the page; so do the settings.
    await page.resize(760, 650);
    await page.until(`getComputedStyle(document.querySelector('.memory-browser')).gridTemplateColumns.trim().split(/\\s+/).length === 1`, "the memory under the list in a narrow window");
    assert.equal(await page.evaluate(`getComputedStyle(document.querySelector('.memory-maintenance')).gridTemplateColumns.trim().split(/\\s+/).length`), 1);
    assert.deepEqual(await page.evaluate(overflow), []);
    await openSettings(page);
    assert.equal(await page.evaluate(`getComputedStyle(document.querySelector('.memory-settings .settings-grid')).gridTemplateColumns.trim().split(/\\s+/).length`), 1);
    assert.deepEqual(await page.evaluate(overflow), []);
    assert.equal(await page.evaluate(`document.querySelector('.memory-settings').scrollWidth <= document.documentElement.clientWidth`), true);
    assert.deepEqual(page.problems, []);
  }, options);
});

test("dozens of memories that wait are gone through by tier: the routine ones at once, the others by the rows that are checked, and what the host could not do is said", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    // 60 more wait beside the two of the page: 46 are routine, 16 are to be read one by one.
    await seeded(page, { pending: 60 }, 4);
    const routine = tier(".memory-pending", "routine"), review = tier(".memory-pending", "needs_review");
    assert.equal(await page.evaluate(`document.querySelector('.memory-pending-title strong').textContent`), "62 memories wait for your review");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.memory-pending-tier')].map(tag => tag.textContent)`), ["Ready to accept · 46", "Needs individual review · 16"]);
    await page.click(".memory-pending-review");
    await page.until(`document.querySelectorAll('.memory-pending .memory-triage-list > li').length === 62`, "the queue");
    assert.equal(await page.evaluate(tierHeading(routine)), "Ready to accept|46|46 of 46 selected|Accept all routine (46)|false");
    assert.equal(await page.evaluate(tierHeading(review)), "Needs individual review|16|0 of 16 selected|Accept selected (0)|true");
    // Each list is as tall as a few rows and scrolls, a row is one line and what it is about, and every row to read says why.
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.memory-pending .memory-triage-list')].map(list => list.clientHeight <= 360 && list.scrollHeight > list.clientHeight)`), [true, true]);
    assert.equal(await page.evaluate(`document.querySelector(${JSON.stringify(routine)} + ' .memory-triage-list > li').getBoundingClientRect().height < 60`), true);
    assert.deepEqual(await page.evaluate(`[...new Set([...document.querySelectorAll(${JSON.stringify(review)} + ' .memory-triage-list > li')].map(row => row.querySelector('.memory-review-reason')?.textContent))]`),
      ["Session accessed external web/MCP/browser context; validate individually.", "Applies across projects (user scope).", "Updates an existing memory rather than adding a new note."]);

    // Two routine rows are unchecked: the button accepts the others, and the host is told to refuse what is not routine.
    await page.click(`${routine} .memory-triage-list > li:nth-child(2) .memory-check`);
    await page.click(`${routine} .memory-triage-list > li:nth-child(3) .memory-check`);
    await page.until(`${tierHeading(routine)} === 'Ready to accept|46|44 of 46 selected|Accept selected (44)|false'`, "two rows unchecked");
    await page.click(`${routine} .memory-triage-accept`);
    await page.until(`${tierHeading(routine)} === 'Ready to accept|2|0 of 2 selected|Accept selected (0)|true'`, "the 44 accepted, the two unchecked left as they were");
    assert.deepEqual(await page.evaluate(`(request => [request.items.length, request.routineOnly, request.items[0], request.items.some(item => item.id === 'waiting-000' || item.id === 'waiting-001')])(${calls("acceptPendingBatch")}.at(-1))`),
      [44, true, { scope: "project", id: "feedback-extracted-i9j0", expectedRevision: "rev-feedback-extracted-i9j0" }, false]);
    assert.equal(await page.evaluate(notice), "44 memories were accepted.");
    assert.equal(await page.evaluate(`document.querySelector('.memory-review-count').textContent`), "20");
    assert.equal(await page.evaluate(`${calls("acceptPending")}.length`), 0, "one call for all of them");

    // The host cannot do one of the two that are left: the page says how many were done and why the other was not, and shows what was done.
    await page.evaluate(`memoryFixture.held.refused = ['waiting-001']; true`);
    await page.click(`${routine} .memory-triage-all`);
    await page.until(`${tierHeading(routine)} === 'Ready to accept|2|2 of 2 selected|Accept all routine (2)|false'`, "both checked again");
    await page.click(`${routine} .memory-triage-accept`);
    await page.until(`${tierHeading(routine)}?.startsWith('Ready to accept|1|')`, "the one the host accepted left the list");
    assert.equal(await page.evaluate(`document.querySelector('.memory-settings [role=alert].bp6-callout').textContent`), "1 done, 1 not done.waiting-001: The file is in use.");
    assert.equal(await page.evaluate(`document.querySelector(${JSON.stringify(routine)} + ' .memory-triage-list > li').dataset.memoryId`), "waiting-001");
    await page.evaluate(`memoryFixture.held.refused = []; true`);

    // The rows to read one by one: the ones that are checked are accepted together, without the promise that they are routine.
    await page.click(`${review} .memory-triage-list > li:nth-child(1) .memory-check`);
    await page.click(`${review} .memory-triage-list > li:nth-child(2) .memory-check`);
    await page.until(`${tierHeading(review)} === 'Needs individual review|16|2 of 16 selected|Accept selected (2)|false'`, "two rows checked");
    await page.click(`${review} .memory-triage-accept`);
    await page.until(`${tierHeading(review)} === 'Needs individual review|14|0 of 14 selected|Accept selected (0)|true'`, "the two accepted");
    assert.deepEqual(await page.evaluate(`(request => [request.items.map(item => item.id).join(), request.routineOnly])(${calls("acceptPendingBatch")}.at(-1))`), ["project-tainted-k1l2,waiting-003", null]);
    // The rest is rejected together, after a question: a rejected memory is deleted.
    await page.click(`${review} .memory-triage-all`);
    await page.until(`${tierHeading(review)} === 'Needs individual review|14|14 of 14 selected|Accept selected (14)|false'`, "every row checked");
    await page.click(`${review} .memory-triage-reject`);
    await page.until(`document.querySelector('.memory-triage-reject-confirm')`, "the question");
    assert.equal(await page.evaluate(`document.querySelector('.memory-triage-reject-confirm').closest('.provider-settings-confirm').querySelector('p').textContent + '|' + document.querySelector('.memory-triage-reject-confirm').textContent`),
      "Reject and delete the checked memories? This cannot be undone.|Reject selected (14)");
    assert.equal(await page.evaluate(`${calls("rejectPendingBatch")}.length`), 0, "nothing is rejected before the answer");
    await page.click(".memory-triage-reject-confirm");
    await page.until(`!document.querySelector(${JSON.stringify(review)}) && ${notice} === '14 memories were rejected and deleted.'`, "the tier rejected and gone");
    assert.deepEqual(await page.evaluate(`(request => [request.items.length, request.routineOnly])(${calls("rejectPendingBatch")}.at(-1))`), [14, null]);
    // A tier folds to its heading.
    await page.click(`${routine} .memory-triage-toggle`);
    await page.until(`!document.querySelector(${JSON.stringify(routine)} + ' .memory-triage-list') && ${tierHeading(routine)} === 'Ready to accept|1|||'`, "the folded tier");
    assert.deepEqual(await page.evaluate(overflow), []);
    assert.deepEqual(page.problems, []);
  }, options);
});

test("dozens of hygiene proposals are gone through by tier: the routine cleanups applied at once, the others by the rows that are checked", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    // 30 more proposals beside the two of the page: 21 are routine, 11 are to be read one by one.
    await seeded(page, { proposals: 30 }, 4);
    const routine = tier(".memory-hygiene", "routine"), review = tier(".memory-hygiene", "needs_review");
    assert.equal(await page.evaluate(`document.querySelector('.memory-proposal-count').textContent`), "32");
    assert.equal(await page.evaluate(tierHeading(routine)), "Routine cleanups|21|21 of 21 selected|Apply all routine (21)|false");
    assert.equal(await page.evaluate(tierHeading(review)), "Needs individual review|11|0 of 11 selected|Accept selected (0)|true");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.memory-hygiene .memory-triage-list')].map(list => list.clientHeight <= 360 && list.scrollHeight > list.clientHeight)`), [true, true]);
    assert.equal(await page.evaluate(`[...document.querySelectorAll(${JSON.stringify(review)} + ' .memory-proposal')].every(row => row.querySelector('.memory-review-reason')?.textContent.length > 10)`), true);

    // Apply all routine: one call, which the host does not apply to what it does not hold to be routine.
    await page.click(`${routine} .memory-triage-accept`);
    await page.until(`!document.querySelector(${JSON.stringify(routine)}) && ${notice} === '21 proposals were applied.'`, "the routine cleanups applied");
    assert.deepEqual(await page.evaluate(`(request => [request.items.length, request.routineOnly, request.items[0], request.expectedEpoch, request.projectId])(${calls("acceptProposalsBatch")}.at(-1))`),
      [21, true, { scope: "project", id: "proposal-merge", expectedRevision: null }, "epoch", "project-1"]);
    assert.equal(await page.evaluate(`document.querySelector('.memory-proposal-count').textContent + '|' + ${calls("acceptProposal")}.length`), "11|0");

    // Three of the others are checked and rejected together: a proposal that is rejected changes no memory, so nothing is asked.
    for (const index of [1, 2, 3]) await page.click(`${review} .memory-triage-list > li:nth-child(${index}) .memory-check`);
    await page.until(`${tierHeading(review)} === 'Needs individual review|11|3 of 11 selected|Accept selected (3)|false'`, "three rows checked");
    await page.click(`${review} .memory-triage-reject`);
    await page.until(`${tierHeading(review)} === 'Needs individual review|8|0 of 8 selected|Accept selected (0)|true'`, "the three rejected");
    assert.deepEqual(await page.evaluate(`(request => [request.items.map(item => item.scope + ':' + item.id).join(), request.routineOnly])(${calls("rejectProposalsBatch")}.at(-1))`),
      ["user:proposal-stale,project:cleanup-002,project:cleanup-005", null]);
    assert.equal(await page.evaluate(notice), "3 proposals were rejected.");
    // One is accepted by itself, the rest together.
    await page.clickText(`${review} .memory-proposal[data-proposal-id="cleanup-008"] button`, "Accept");
    await page.until(`${tierHeading(review)}?.startsWith('Needs individual review|7|')`, "the proposal accepted by itself");
    assert.deepEqual(await page.evaluate(`${calls("acceptProposal")}.map(request => request.proposalId)`), ["cleanup-008"]);
    await page.click(`${review} .memory-triage-all`);
    await page.until(`${tierHeading(review)} === 'Needs individual review|7|7 of 7 selected|Accept selected (7)|false'`, "every row checked");
    await page.click(`${review} .memory-triage-accept`);
    await page.until(`document.querySelector('.memory-hygiene .memory-empty')?.textContent === 'No proposal waits.' && ${notice} === '7 proposals were applied.'`, "the rest applied");
    assert.deepEqual(await page.evaluate(`(request => [request.items.length, request.routineOnly])(${calls("acceptProposalsBatch")}.at(-1))`), [7, null]);
    assert.deepEqual(page.problems, []);
  }, options);
});

test("hundreds of memories stay a list as tall as a few rows: sorted, grouped and folded, and moved to the Trash or restored by the rows that are checked", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await seeded(page, { active: 240 }, 244);
    const bar = (name: string) => `document.querySelector('.memory-list-bar .${name}')?.textContent`;
    const groups = `[...document.querySelectorAll('.memory-rows > .memory-group')].map(group => group.dataset.memoryGroup + '=' + group.querySelector('.memory-group-toggle').textContent)`;
    // The list scrolls within its own height, beside the memory shown; a row is two lines, whatever its memory says.
    assert.equal(await page.evaluate(`(list => list.clientHeight <= 520 && list.scrollHeight > list.clientHeight * 10)(document.querySelector('.memory-rows'))`), true);
    assert.equal(await page.evaluate(`[...document.querySelectorAll(${JSON.stringify(rows)})].slice(0, 12).every(row => row.getBoundingClientRect().height <= 54)`), true);
    assert.equal(await page.evaluate(`(text => text.scrollWidth >= text.clientWidth && getComputedStyle(text).whiteSpace)(document.querySelector('.memory-row-description'))`), "nowrap");
    assert.equal(await page.evaluate(`document.querySelector('.memory-explorer').getBoundingClientRect().height < 900`), true, "the page is as short as with four memories");
    assert.equal(await page.evaluate(bar("memory-select-all")), "Select all (244)");

    // The order: the last changed first, then the last created, by name, or by type.
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.memory-sort option')].map(option => option.value + '=' + option.textContent)`),
      ["updated=Recently updated", "newest=Newest", "name=Name A–Z", "type=Type"]);
    assert.deepEqual(await page.evaluate(`${names}.slice(0, 6)`),
      ["Staging DB reset needs --seed-minimal", "Release train leaves on Thursdays", "Prefers terse answers", "Latency dashboards", "Bulk memory 000", "Bulk memory 001"]);
    await page.evaluate(set(".memory-sort select", "newest", "HTMLSelectElement"));
    await page.until(`${names}[4] === 'Bulk memory 012'`, "the last created first");
    await page.evaluate(set(".memory-sort select", "name", "HTMLSelectElement"));
    await page.until(`${names}[0] === 'Bulk memory 000' && ${names}[9] === 'Bulk memory 009' && ${names}[240] === 'Latency dashboards'`, "the names in their order");
    await page.evaluate(set(".memory-sort select", "type", "HTMLSelectElement"));
    await page.until(`${names}[0] === 'Bulk memory 001' && ${names}[60] === 'Prefers terse answers' && document.querySelectorAll('.memory-row')[61].dataset.memoryType === 'feedback'`, "the types in their order, by name within one");

    // Groups: one heading for each type, with its count; a heading folds its rows away.
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.memory-grouping option')].map(option => option.value + '=' + option.textContent)`), ["none=None", "type=Type", "origin=Origin", "scope=Scope"]);
    await page.evaluate(set(".memory-grouping select", "origin", "HTMLSelectElement"));
    await page.until(`document.querySelectorAll('.memory-rows > .memory-group').length === 4`, "the groups by origin");
    assert.deepEqual(await page.evaluate(groups), ["user=Written by you62", "agent=Saved by an agent61", "extracted=Extracted60", "imported=Imported61"]);
    await page.evaluate(set(".memory-grouping select", "scope", "HTMLSelectElement"));
    await page.until(`${groups}.join() === 'project=Project122,space=Space61,user=User61'`, "the groups by scope");
    await page.evaluate(set(".memory-grouping select", "type", "HTMLSelectElement"));
    await page.until(`${groups}.join() === 'user=Preference61,feedback=Feedback61,project=Project fact61,reference=Reference61'`, "the groups by type");
    await page.click(`.memory-group[data-memory-group="user"] .memory-group-toggle`);
    await page.until(`document.querySelectorAll(${JSON.stringify(rows)}).length === 183 && document.querySelector('.memory-group[data-memory-group="user"] .memory-group-toggle').getAttribute('aria-expanded') === 'false'`, "the folded group");
    // Down moves through the rows that are drawn.
    await page.click(".memory-row");
    await page.key("ArrowDown", 40);
    await page.until(`(next => next.dataset.memoryType === 'feedback' && document.activeElement === next && ${detail}.dataset.memoryDetail === next.dataset.memoryId)(document.querySelectorAll('.memory-row')[1])`, "the next row of the list");

    // The check box of a group checks its rows, also folded; the bar says how many are checked and moves them to the Trash in one call.
    await page.click(`.memory-group[data-memory-group="user"] .memory-check`);
    await page.until(`${bar("memory-select-all")} === '61 of 244 selected' && ${bar("memory-bulk-delete")} === 'Move 61 to Trash'`, "the group checked");
    await page.click(".memory-bulk-delete");
    await page.until(`${groups}.join() === 'feedback=Feedback61,project=Project fact61,reference=Reference61' && ${bar("memory-select-all")} === 'Select all (183)'`, "the group in the Trash, and nothing checked");
    assert.deepEqual(await page.evaluate(`(request => [request.items.length, [...new Set(request.items.map(item => item.scope))].sort().join(), request.items.some(item => item.id === 'user-terse-answers-e5f6'), request.routineOnly, request.spaceId])(${calls("deleteBatch")}.at(-1))`),
      [61, "space,user", true, null, "personal"]);
    assert.equal(await page.evaluate(`${notice} + '|' + ${calls("delete")}.length`), "61 memories were moved to the Trash.|0");
    // Rows are checked one by one too, and Clear unchecks them.
    await page.click(`${rows} .memory-check`);
    await page.click(`${rows} .memory-check`, 3);
    await page.until(`${bar("memory-select-all")} === '2 of 183 selected' && ${bar("memory-bulk-delete")} === 'Move 2 to Trash'`, "two rows checked");
    await page.click(".memory-bulk-clear");
    await page.until(`${bar("memory-select-all")} === 'Select all (183)' && !document.querySelector('.memory-bulk-delete')`, "nothing checked");
    await page.evaluate(set(".memory-grouping select", "none", "HTMLSelectElement"));

    // The Trash restores what is checked; what the host could not restore stays, and the page says why.
    await page.clickText(".memory-scopes button", "Trash (62)");
    await page.until(`document.querySelectorAll(${JSON.stringify(rows)}).length === 62 && document.querySelector('.memory-browser').dataset.memoryList === 'trash'`, "the Trash");
    await page.evaluate(`memoryFixture.held.refused = ['feedback-old-m3n4']; true`);
    await page.click(".memory-select-all");
    await page.until(`${bar("memory-select-all")} === '62 of 62 selected' && ${bar("memory-bulk-restore")} === 'Restore 62'`, "the Trash checked");
    assert.equal(await page.evaluate(`document.querySelector('.memory-bulk-delete')`), null);
    await page.click(".memory-bulk-restore");
    await page.until(`document.querySelectorAll(${JSON.stringify(rows)}).length === 1 && [...document.querySelectorAll('.memory-scopes button')].some(button => button.textContent === 'Trash (1)')`, "what was restored left the Trash");
    assert.equal(await page.evaluate(`document.querySelector('.memory-settings [role=alert].bp6-callout').textContent`), "61 done, 1 not done.feedback-old-m3n4: The file is in use.");
    assert.equal(await page.evaluate(`${calls("restoreBatch")}.at(-1).items.length + '|' + ${calls("restore")}.length`), "62|0");

    // A search is shown as the host ranked it, until an order is chosen for it.
    await page.clickText(".memory-scopes button", "All");
    await page.evaluate(set(".memory-search input", "bulk memory 01"));
    await page.until(`document.querySelectorAll(${JSON.stringify(rows)}).length === 10 && document.querySelector('.memory-sort select').value === 'relevance'`, "the search, in the order of the host");
    const found = await page.evaluate<string[]>(`memoryFixture.held.active.filter(item => item.name.toLowerCase().includes('bulk memory 01')).map(item => item.name)`);
    assert.notDeepEqual(found, [...found].sort(), "the host ranks in an order of its own");
    assert.deepEqual(await page.evaluate(`[document.querySelector('.memory-sort option').textContent, ...${names}]`), ["Best match", ...found]);
    await page.evaluate(set(".memory-sort select", "name", "HTMLSelectElement"));
    await page.until(`${names}.join() === ${JSON.stringify([...found].sort().join())} && document.querySelector('.memory-sort select').value === 'name'`, "the search, by name");
    await page.evaluate(set(".memory-search input", ""));
    await page.until(`document.querySelectorAll(${JSON.stringify(rows)}).length === 244 && document.querySelectorAll('.memory-sort option').length === 4`, "every memory again");
    assert.deepEqual(await page.evaluate(overflow), []);
    assert.deepEqual(page.problems, []);
  }, options);
});

test("a memory that changed since it was shown is not accepted unread, a form is closed with the project it was opened for, and rows of another tab are not kept", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await ready(page);
    const review = tier(".memory-pending", "needs_review"), routine = tier(".memory-pending", "routine");
    const waitingRow = (group: string) => `document.querySelector(${JSON.stringify(group)} + ' .memory-triage-list > li')`;
    await page.click(".memory-pending-review");
    await page.until(`document.querySelectorAll('.memory-pending .memory-triage-list > li').length === 2`, "the queue");

    // The memory changed on the host after it was listed: Accept names the revision it was shown with, the host refuses, and the page reads it again.
    await page.evaluate(`Object.assign(memoryFixture.held.pending[1], { revision: 'rev-changed', description: 'Rewritten since it was listed.' }); true`);
    await page.clickText(`${review} .memory-item-actions button`, "Accept");
    await page.until(`${waitingRow(review)}?.querySelector('.memory-item-description').textContent === 'Rewritten since it was listed.'`, "the memory as it is now");
    assert.deepEqual(await page.evaluate(`${calls("acceptPending")}.at(-1)`), { expectedEpoch: "epoch", spaceId: "personal", projectId: "project-1", scope: "project", id: "project-tainted-k1l2", expectedRevision: "rev-project-tainted-k1l2" });
    assert.equal(await page.evaluate(`document.querySelector('.memory-settings [role=alert].bp6-callout').textContent`), "This memory changed since it was shown. It was read again: review it before you accept it.");
    assert.equal(await page.evaluate(`${names}.includes('Vendor API key rotates monthly')`), false, "nothing was accepted");
    // Accepted again, it is accepted as it is shown now.
    await page.clickText(`${review} .memory-item-actions button`, "Accept");
    await page.until(`!document.querySelector(${JSON.stringify(review)}) && ${names}.includes('Vendor API key rotates monthly')`, "the memory accepted as it was read");
    assert.equal(await page.evaluate(`${calls("acceptPending")}.at(-1).expectedRevision`), "rev-changed");
    // The same for the routine ones accepted together: the one that changed is left, with what the host said, and shown as it is now.
    await page.evaluate(`Object.assign(memoryFixture.held.pending[0], { revision: 'rev-changed-too', name: 'Integration tests need a real database, always' }); true`);
    await page.click(`${routine} .memory-triage-accept`);
    await page.until(`${waitingRow(routine)}?.querySelector('.memory-item-name').textContent === 'Integration tests need a real database, always'`, "the routine memory as it is now");
    assert.equal(await page.evaluate(`document.querySelector('.memory-settings [role=alert].bp6-callout').textContent`), "The memory could not be accepted.Pending memory changed since it was shown; reload and review again.");
    assert.equal(await page.evaluate(`${calls("acceptPendingBatch")}.at(-1).items[0].expectedRevision`), "rev-feedback-extracted-i9j0");

    // A form belongs to the project it was opened for: when the window selects another one, it is closed, and nothing typed in it is saved there.
    await page.clickText(".memory-explorer-heading button", "New memory");
    await page.until(`document.querySelector('.memory-editor #memory-editor-name')`, "the form");
    await page.evaluate(set("#memory-editor-name", "For the first project"));
    await page.evaluate(`memoryFixture.select({ id: 'project-2', name: 'other' }); true`);
    await page.until(`!document.querySelector('.memory-editor') && ${calls("overview")}.at(-1).projectId === 'project-2' && document.querySelectorAll(${JSON.stringify(rows)}).length === 5`, "the form closed, and the page of the other project");
    assert.equal(await page.evaluate(`${calls("save")}.length`), 0);
    // A promotion too, and what it previewed was for the project it was opened for.
    await select(page, "feedback-seed-minimal-a1b2");
    await page.click(".memory-detail .memory-promote-open");
    await page.until(`document.querySelector('.memory-promote-preview')?.dataset.state === 'ready'`, "the preview");
    assert.match(await page.evaluate<string>(`document.querySelector('.memory-promote-lead').textContent`), /becomes part of a file of other that every agent reads/);
    await page.evaluate(`memoryFixture.select({ id: 'project-1', name: 'app' }); true`);
    await page.until(`!document.querySelector('.memory-promote') && ${calls("overview")}.at(-1).projectId === 'project-1'`, "the promotion closed");
    assert.deepEqual(await page.evaluate(`[...new Set(${calls("previewPromotion")}.map(request => request.projectId))]`), ["project-2"]);
    assert.equal(await page.evaluate(`${calls("applyPromotion")}.length`), 0);

    // While another tab is read, the rows of the one before are gone with the memory shown: they are not the memories asked for.
    await page.until(`document.querySelectorAll(${JSON.stringify(rows)}).length === 5 && ${detail}`, "the memories of the first project again");
    const asked = (press: string) => `(async () => { ${press}; await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
      return [document.querySelectorAll(${JSON.stringify(rows)}).length, !!${detail}, document.querySelector('.memory-explorer .memory-empty')?.textContent ?? '',
        [...document.querySelectorAll('.memory-explorer .memory-check input, .memory-detail-actions button')].every(control => control.disabled)].join('|'); })()`;
    await page.evaluate(`memoryFixture.held.listDelay = 600; true`);
    assert.equal(await page.evaluate(asked(`[...document.querySelectorAll('.memory-scopes button')].find(button => button.textContent === 'User').click()`)), "0|false|Loading…|true");
    await page.until(`${names}.join() === 'Prefers terse answers' && ${detail}?.dataset.memoryDetail === 'user-terse-answers-e5f6'`, "the memories of the user");
    // A filter of the same tab narrows the rows it has at once, with the memory shown, and nothing is done to them until the host answered.
    await page.clickText(".memory-scopes button", "All");
    await page.until(`document.querySelectorAll(${JSON.stringify(rows)}).length === 5 && !document.querySelector('.memory-explorer .memory-check input').disabled`, "every memory again");
    assert.equal(await page.evaluate(asked(`[...document.querySelectorAll('.memory-type-pill')].find(button => button.textContent === 'Reference').click()`)), "1|true||true");
    await page.until(`${names}.join() === 'Latency dashboards' && !document.querySelector('.memory-explorer .memory-check input').disabled && !document.querySelector('.memory-detail .memory-edit').disabled`, "the references, and their actions back");
    assert.deepEqual(page.problems, []);
  }, options);
});

test("when an active UI automation session blocks rejecting a pending memory, the notice names it and offers a button to release UI tools", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await ready(page);
    await page.click(".memory-pending-review");
    await page.until(`document.querySelectorAll('.memory-pending .memory-triage-list > li').length === 2`, "pending queue open");

    // Simulate an actively running session holding UI tools.
    await page.evaluate(`memoryFixture.held.uiBlocker = 'Session "Inspect UI" is driving this window with UI tools.'; true`);
    const review = tier(".memory-pending", "needs_review");
    await page.clickText(`${review} .memory-item-actions button`, "Reject");
    await page.until(`document.querySelector('.memory-settings .settings-notice-action')?.textContent === 'Release UI tools'`, "warning notice with release button");
    const warningText = await page.evaluate<string>(`document.querySelector('.memory-settings [role=alert].bp6-callout')?.textContent ?? ''`);
    assert.match(warningText, /An agent is driving this window/);
    assert.match(warningText, /Session "Inspect UI" is driving this window with UI tools\./);
    assert.equal(await page.evaluate(`document.querySelectorAll('.memory-pending .memory-triage-list > li').length`), 2, "pending item stays while blocked");

    // Clicking "Release UI tools" calls releaseUiAutomation and lets the retry succeed.
    await page.click(".memory-settings .settings-notice-action");
    await page.until(`${calls("releaseUiAutomation")}.length === 1 && document.querySelector('.memory-settings [role=status].bp6-callout')?.textContent?.includes('UI tools were released')`, "UI tools released");
    await page.clickText(`${review} .memory-item-actions button`, "Reject");
    await page.until(`document.querySelectorAll('.memory-pending .memory-triage-list > li').length === 1`, "pending item rejected after release");
    assert.deepEqual(await page.evaluate(overflow), []);
    assert.deepEqual(page.problems, []);
  }, options);
});
