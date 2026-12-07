import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas, type Page } from "../statistics/browserHarness";
import { testLimit } from "../testTime";

const options = { entry: "../memory/memorySettings.mount.tsx", fixture: "memoryFixture", rpcFixture: "../demo-api.ts", styles: ["../spaces/spaces.css", "../memory/memory.css"], width: 1400, height: 1100 } as const;

// Sets the value of a field as the user does: React reads the input or change event.
const set = (selector: string, value: string, element: "HTMLInputElement" | "HTMLTextAreaElement" | "HTMLSelectElement" = "HTMLInputElement") => `(() => {
  const field = document.querySelector(${JSON.stringify(selector)});
  Object.getOwnPropertyDescriptor(${element}.prototype, 'value').set.call(field, ${JSON.stringify(value)});
  field.dispatchEvent(new Event(${element === "HTMLSelectElement" ? "'change'" : "'input'"}, { bubbles: true })); return true; })()`;
const calls = (name: string) => `memoryFixture.state.calls.filter(call => call.name === ${JSON.stringify(name)}).map(call => call.request)`;
const rows = ".memory-explorer .memory-rows > li";
const names = `[...document.querySelectorAll('.memory-explorer .memory-row-name')].map(name => name.textContent)`;
const row = (id: string) => `.memory-explorer .memory-row[data-memory-id="${id}"]`;
const detail = "document.querySelector('.memory-explorer .memory-detail')";
const pageTab = (name: string) => `.memory-page-tabs [data-memory-page-tab="${name}"]`;
const panel = `document.querySelector('.memory-panel')?.dataset.memoryPanel`;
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
    await ready(page);
    assert.equal(await page.evaluate(`!!document.querySelector('#settings-memory-enabled')`), false, "one tab is shown at a time");
    // Where the memories are: the folders, with what is not there yet said.
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.settings-file-location')].map(row => row.querySelector('code').textContent + (row.dataset.missing ? ' (missing)' : ''))`),
      ["C:\\Users\\dev\\.alta\\memory", "C:\\Users\\dev\\.alta\\memory\\user (missing)"]);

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
    // The banner counts what waits, above the memories; its queue opens on Review.
    assert.equal(await page.evaluate(`document.querySelector('.memory-pending-title strong').textContent + '|' + document.querySelector('.memory-pending-count').textContent`), "2 memories wait for your review|2");
    assert.equal(await page.evaluate(`document.querySelector('.memory-panel > :first-child').classList.contains('memory-pending')`), true);
    assert.equal(await page.evaluate(`document.querySelectorAll('.memory-pending-list > li').length`), 0);
    await page.click(".memory-pending-review");
    await page.until(`document.querySelectorAll('.memory-pending-list > li').length === 2`, "the queue");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.memory-pending-list > li')].map(row => row.querySelector('.memory-item-name').textContent + '|' + row.querySelector('.memory-origin').textContent)`),
      ["Integration tests need a real database|Extracted", "Vendor API key rotates monthly|Saved by an agent"]);
    // What a memory that waits says is one click away, before it is accepted.
    await page.click(".memory-pending-list > li .memory-item-toggle");
    await page.until(`document.querySelector('.memory-pending-list .memory-item-body pre')?.textContent === 'Text of feedback-extracted-i9j0.'`, "the text of the memory that waits");

    // Accept: the memory becomes one of the user's, and the tab counts one less.
    await page.clickText(".memory-pending-list > li:first-child button", "Accept");
    await page.until(`document.querySelectorAll('.memory-pending-list > li').length === 1 && ${names}.includes('Integration tests need a real database')`, "the accepted memory");
    assert.deepEqual(await page.evaluate(calls("acceptPending")), [{ expectedEpoch: "epoch", spaceId: "personal", projectId: "project-1", scope: "project", id: "feedback-extracted-i9j0" }]);
    assert.equal(await page.evaluate(`document.querySelector('.memory-settings [role=status].bp6-callout')?.textContent`), "The memory was accepted.");
    assert.equal(await page.evaluate(`document.querySelector(${JSON.stringify(row("feedback-extracted-i9j0"))}).dataset.memoryOrigin + '|' + document.querySelector('.memory-review-count').textContent`), "user|3");
    // Reject: it is deleted, and the banner goes with the last one.
    await page.clickText(".memory-pending-list > li button", "Reject");
    await page.until(`!document.querySelector('.memory-pending')`, "the banner gone");
    assert.deepEqual(await page.evaluate(`${calls("rejectPending")}.map(request => request.id)`), ["project-tainted-k1l2"]);
    assert.equal(await page.evaluate(`${names}.includes('Vendor API key rotates monthly')`), false);

    // Delete, from the memory shown, moves it to the Trash, where Restore brings it back.
    await select(page, "user-terse-answers-e5f6");
    await page.click(".memory-detail .memory-delete");
    await page.until(`!document.querySelector(${JSON.stringify(row("user-terse-answers-e5f6"))}) && [...document.querySelectorAll('.memory-scopes button')].some(button => button.textContent === 'Trash (2)')`, "the memory in the Trash");
    assert.deepEqual(await page.evaluate(`${calls("delete")}.at(-1)`), { expectedEpoch: "epoch", spaceId: "personal", projectId: "project-1", scope: "user", id: "user-terse-answers-e5f6" });
    await page.clickText(".memory-scopes button", "Trash (2)");
    await page.until(`${names}.length === 2 && document.querySelector('.memory-browser').dataset.memoryList === 'trash'`, "the Trash");
    assert.deepEqual(await page.evaluate(names), ["Prefers terse answers", "Old habit"]);
    assert.deepEqual(await page.evaluate(`[${detail}.dataset.memoryBucket, [...${detail}.querySelectorAll('.memory-detail-actions button')].map(button => button.textContent).join('|')]`), ["trash", "Restore"]);
    assert.equal(await page.evaluate(`[...document.querySelectorAll('.memory-explorer-heading button')].find(button => button.textContent === 'New memory').disabled`), true);
    await page.click(".memory-detail .memory-restore");
    await page.until(`${names}.length === 1 && [...document.querySelectorAll('.memory-scopes button')].some(button => button.textContent === 'Trash (1)')`, "the restored memory left the Trash");
    assert.deepEqual(await page.evaluate(`${calls("restore")}.at(-1)`), { expectedEpoch: "epoch", spaceId: "personal", projectId: "project-1", scope: "user", id: "user-terse-answers-e5f6" });
    await page.clickText(".memory-scopes button", "User");
    await page.until(`${names}.join() === 'Prefers terse answers'`, "the memory back in its scope");
    assert.deepEqual(page.problems, []);
  }, options);
});

test("a memory is written and edited in its form, which says why a secret was refused", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await ready(page);
    await page.clickText(".memory-explorer-heading button", "New memory");
    await page.until(`document.querySelector('.memory-editor #memory-editor-name')`, "the form");
    assert.equal(await page.evaluate(`document.querySelector('.memory-editor .bp6-dialog-header').textContent.trim()`), "New memory");
    assert.equal(await page.evaluate(`document.querySelector('#memory-editor-scope').value + '|' + document.querySelector('#memory-editor-type').value + '|' + document.querySelector('.memory-editor-save').disabled`), "project|feedback|true");
    await page.evaluate(set("#memory-editor-name", "Deploy key"));
    await page.evaluate(set("#memory-editor-description", "How the deploy job signs in."));
    await page.evaluate(set("#memory-editor-body", "token = ghp_0123456789abcdefghijklmnopqrstuvwxyz", "HTMLTextAreaElement"));
    await page.evaluate(set("#memory-editor-type", "reference", "HTMLSelectElement"));
    // The host refuses a secret: the form says so, names the rule the host gave, and keeps what was typed.
    await page.evaluate(`memoryFixture.held.saveRefusal = { status: 'secret_detected', errorMessage: 'Rule github-pat matched.' }`);
    await page.click(".memory-editor-save");
    await page.until(`document.querySelector('.memory-editor-failure')`, "the refusal");
    assert.equal(await page.evaluate(`document.querySelector('.memory-editor-failure').dataset.secret + '|' + document.querySelector('.memory-editor-failure strong').textContent + '|' + document.querySelector('.memory-editor-failure .config-editor-diagnostic').textContent`),
      "true|This looks like a secret, so it was not saved.|Rule github-pat matched.");
    assert.equal(await page.evaluate(`document.querySelector('.memory-editor-failure').textContent.includes('ghp_')`), false, "the secret is not repeated");
    assert.equal(await page.evaluate(`document.querySelector('#memory-editor-name').value`), "Deploy key");
    // Without the secret, it is saved and listed.
    await page.evaluate(`memoryFixture.held.saveRefusal = null`);
    await page.evaluate(set("#memory-editor-body", "The deploy job signs in with the key of the vault entry `deploy`.", "HTMLTextAreaElement"));
    await page.click(".memory-editor-save");
    await page.until(`!document.querySelector('.memory-editor') && ${names}[0] === 'Deploy key'`, "the saved memory");
    assert.deepEqual(await page.evaluate(`${calls("save")}.at(-1)`), { expectedEpoch: "epoch", spaceId: "personal", projectId: "project-1", scope: "project", type: "reference", name: "Deploy key",
      description: "How the deploy job signs in.", body: "The deploy job signs in with the key of the vault entry `deploy`.", id: null, expectedRevision: null });

    // Editing the memory shown sends the id and the revision the form was opened with; the scope stays.
    await select(page, "project-release-train-c3d4");
    await page.click(".memory-detail .memory-edit");
    await page.until(`document.querySelector('#memory-editor-name')?.value === 'Release train leaves on Thursdays'`, "the form of the memory");
    assert.equal(await page.evaluate(`document.querySelector('#memory-editor-scope').disabled`), true);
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
    await page.evaluate(set("#memory-promote-paths", "scripts/**/*.ps1"));
    await page.until(`${calls("previewPromotion")}.at(-1).rulePaths === 'scripts/**/*.ps1'`, "the preview with the paths");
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
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.memory-proposal')].map(row => [row.dataset.proposalKind, row.querySelector('.memory-proposal-kind').textContent,
      row.querySelector('.memory-proposal-rationale').textContent, [...row.querySelectorAll('.memory-proposal-targets code')].map(code => code.textContent).join('+'),
      row.querySelector('.memory-proposal-text pre')?.textContent ?? null].join('|'))`),
    ["merge|Merge|They are read together.|feedback-seed-minimal-a1b2+project-release-train-c3d4|Seed minimally; release on Thursdays.", "archive_stale|Archive a stale memory|Not confirmed in six months.|user-terse-answers-e5f6|"]);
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
    assert.equal(await page.evaluate(`document.querySelector('#composer-memory-session-1').value + '|' + document.querySelector('.composer-memory-note').textContent`),
      "read_write|Agents read the memories of the session and save what they learn.");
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

    // A private session: memory is off whatever is chosen, and the row says it.
    await page.evaluate(`Object.assign(memoryFixture.held.session, { requested: 'read_write', effective: 'off', confidential: true }); memoryFixture.reload()`);
    await page.until(`document.querySelector('.composer-memory')?.dataset.confidential === 'true'`, "the private session");
    assert.equal(await page.evaluate(`document.querySelector('#composer-memory-session-1').disabled + '|' + document.querySelector('.composer-memory-note').textContent`),
      "true|Private session: memory is off, whatever is chosen here.");

    // The receipts: what was loaded, left to the provider and blocked; a blocked file opens the list.
    assert.equal(await page.evaluate(`document.querySelector('.prompt-receipts').open`), true);
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.prompt-receipts-counts .bp6-tag')].map(tag => tag.textContent)`), ["1 · Blocked", "1 · Left to the provider", "2 · Loaded"]);
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.prompt-receipt')].map(row => [row.dataset.status, row.querySelector('.prompt-receipt-path').textContent,
      row.querySelector('.prompt-receipt-kind').textContent, row.querySelector('.prompt-receipt-reason').textContent, row.querySelector('.prompt-receipt-size').textContent].join('|'))`),
    ["loaded|AGENTS.md|Project instructions||5 KiB", "delegated|CLAUDE.md|Project instructions|native Claude Code loader|", "loaded|.alta/rules/tests.md|Rule for some paths|src/**/*.test.ts|16 B",
      "blocked|~/secrets/.env|Imported file|protected sensitive file|"]);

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
