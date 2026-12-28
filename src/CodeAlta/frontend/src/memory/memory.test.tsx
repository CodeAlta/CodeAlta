import assert from "node:assert/strict";
import test from "node:test";
import { createElement, type ReactElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { MemoryHygieneProposalDto, MemoryOverviewResponse, MemoryRecordDto, MemorySettingsDto } from "#neoastra";
import { commandDefinitions, searchCommands } from "../commandRegistry";
import { locales, messages, translate } from "../localization";
import { providerEdit, providerForm, providerFormDirty } from "../providerForm";
import { builtInSettings } from "../settings/settingsCatalog";
import { settingsPageOf } from "../settings/settingsPages";
import { ShellLanguageContext } from "../shellLanguage";
import { createSystemPromptCache } from "../systemPromptReader";
import { readPromptReceipts, receiptCounts, SystemPromptReceipts } from "../SystemPromptReceipts";
import { buildTimelineItems, type HistoryEntry } from "../timeline";
import { MemoryCard } from "./MemoryCard";
import { MemoryControls } from "./MemoryControls";
import { MemoryDetail } from "./MemoryDetail";
import { MemoryHygienePanel } from "./MemoryHygienePanel";
import { batchFailureDetail, batchItems, byReviewTier, formatBytes, groupMemories, groupName, memoryDisabledReasons, modeName, promotionTargets, reviewTierOf, rulePathsOf, saveFailure, settingBounds, settingNumber,
  snapshotUsage, sortMemories, typeName } from "./memoryModel";
import { isMemoryCommand, readMemoryNote } from "./memoryNote";
import { MemoryPendingBanner } from "./MemoryPendingBanner";
import { MemorySettings } from "./MemorySettings";
import { MemoryTriageGroup } from "./MemoryTriage";
import { memoryMessages } from "./messages";
import { memoryPageLink, memoryPageTabs, memoryReviewCount, memoryTabOfSetting, memoryTabStatus, readMemoryPageLink } from "./memoryTabs";
import { MemoryNoteLine, MemorySettingsLink, OpenMemorySettingsContext } from "./memoryTimeline";
import { forgetNotice, SessionMemoryModeSelect, sessionMemoryNote, type SessionMemoryState } from "./SessionMemoryModeSelect";

const never = () => assert.fail("rendering must not act");
// The host is asked nothing while a page is drawn.
const silent = () => new Promise<never>(() => { });
const render = (element: ReactElement, locale = "en") =>
  renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale: locale as "en", choice: locale as "en", setLanguage: never } }, element));
const t = (key: Parameters<typeof translate>[1], values?: Record<string, string | number>) => translate("en", key, values);

const settings: MemorySettingsDto = { enabled: true, defaultSessionMode: "read_write", indexMaxLines: 60, indexMaxBytes: 6144, autoRecall: false, autoRecallMaxItems: 3,
  autoExtract: false, extractIdleMinutes: 10, extractMinTurns: 2, autoConsolidate: false, consolidateMinHours: 24, consolidateMinSessions: 5, ignoreExternalContext: true,
  trustedMcpServers: ["docs"], allowCrossProviderBackground: false, maxBackgroundRunsPerDay: 20 };
const overview: MemoryOverviewResponse = { status: "ok", settings, spaceId: "personal", spaceEnabled: true, projectKey: "github.com/acme/app", projectDisabled: false, activeCount: 3,
  pendingCount: 1, trashCount: 2, snapshotLines: 14, snapshotMaxLines: 60, snapshotBytes: 1843, snapshotMaxBytes: 6144, snapshotTruncated: false, proposals: [], recentLog: [],
  claudeImportAvailable: true, diagnostics: [] };
const memory = (values: Partial<MemoryRecordDto> = {}): MemoryRecordDto => ({ id: "feedback-seed-minimal-a1b2", scope: "project", scopeKey: "project:github.com/acme/app", bucket: "active",
  type: "feedback", origin: "user", name: "Staging DB reset needs --seed-minimal", description: "Run reset-db.ps1 with --seed-minimal to avoid the 12-minute fixtures.",
  body: "Pass `--seed-minimal` when resetting the staging database.", created: "2026-12-01T10:00:00Z", modified: "2026-12-05T08:30:00Z", revision: "rev-1", sourceSessions: [], ...values });

test("the Memory page is read before it is shown, and is a page of Settings its command opens", () => {
  const html = render(createElement(MemorySettings, { epoch: "e", spaceId: "personal", project: null,
    api: new Proxy({}, { get: (_target, name) => name === "overview" ? silent : never }) as never,
    filesApi: { list: silent, open: never, reveal: never } }));
  assert.match(html, /<span class="eyebrow">Agent &amp; models<\/span><h1>Memory<\/h1>/);
  assert.match(html, /What CodeAlta remembers for you across sessions and providers/);
  assert.match(html, /Loading…/);
  assert.equal(html.includes("settings-memory-enabled"), false);

  assert.deepEqual([settingsPageOf("memory")?.label, settingsPageOf("memory")?.group, settingsPageOf("memory")?.icon], ["Memory", "Agent & models", "memory"]);
  const command = commandDefinitions.find(definition => definition.id === "memory")!;
  assert.deepEqual([command.name, command.label, command.category], ["memory", "Memory", "General"]);
  assert.equal(searchCommands("/memory", definition => definition.label, definition => definition.description)[0].id, "memory", "/memory finds the command first");
});

test("the page has two tabs, and a setting, a link or the search of Settings opens the tab that holds it", () => {
  assert.deepEqual([...memoryPageTabs], ["settings", "memories"], "the settings first, the memories after");
  // Every setting of the page in the catalog is on one of its tabs: the ones of [memory] on Settings, what the page lists on Memories.
  const onPage = builtInSettings.filter(entry => entry.page === "memory");
  assert.ok(onPage.length >= 19);
  for (const entry of onPage) assert.equal(memoryTabOfSetting(entry.id), entry.kind === "collection" ? "memories" : "settings", entry.id);
  assert.equal(memoryTabOfSetting("search.enabled"), undefined);
  assert.equal(readMemoryPageLink("memory"), "settings", "the page opens on its settings");
  assert.equal(readMemoryPageLink(memoryPageLink("memories")), "memories", "what the timeline and the Agent chip open");
  assert.equal(readMemoryPageLink("memory", "memory.auto_recall"), "settings");
  assert.equal(readMemoryPageLink("memory", "memory.hygiene"), "memories");
  assert.equal(readMemoryPageLink(memoryPageLink("settings")), "settings");
  for (const page of ["memory/other", "memory/settings/more", "models", "memories", ""]) assert.equal(readMemoryPageLink(page, "memory.enabled"), undefined, page);

  // What each tab says of itself: the memories and what waits, the mode of new sessions or that memory is off.
  const proposal = { id: "p", scope: "project", kind: "merge", targetIds: [], proposedName: null, proposedDescription: null, proposedBody: null, proposedType: null, rationale: "", createdAt: "", status: "pending", reviewTier: "routine" };
  assert.equal(memoryReviewCount(overview), 1);
  assert.equal(memoryReviewCount({ pendingCount: 2, proposals: [proposal, proposal] }), 4);
  assert.equal(memoryTabStatus("memories", overview, t), "3 · 1 to review");
  assert.equal(memoryTabStatus("memories", { ...overview, pendingCount: 0 }, t), "3");
  assert.equal(memoryTabStatus("memories", { ...overview, proposals: [proposal, proposal] }, t), "3 · 3 to review");
  assert.equal(memoryTabStatus("settings", overview, t), "Read & learn");
  assert.equal(memoryTabStatus("settings", { ...overview, settings: { ...settings, enabled: false } }, t), "Off");
  assert.equal(memoryTabStatus("settings", { ...overview, settings: { ...settings, defaultSessionMode: "newer" } }, t), "newer");
});

test("the memory selected is shown whole: what it is, the facts of its file and its actions", () => {
  // Its text is drawn as Markdown by the page (memorySettings.browser.test.ts): a memory without text needs no page to be drawn.
  const html = render(createElement(MemoryDetail, { item: memory({ origin: "agent", promotedTo: "AGENTS.md", sourceSessions: ["s1", "s2"], body: "  " }),
    actions: createElement("button", null, "Act") }));
  assert.match(html, /^<article class="memory-detail" aria-label="Staging DB reset needs --seed-minimal" data-memory-detail="feedback-seed-minimal-a1b2" data-memory-scope="project" data-memory-bucket="active">/);
  assert.match(html, /<h3[^>]*>Staging DB reset needs --seed-minimal<\/h3><span class="memory-detail-actions"><button>Act<\/button><\/span>/);
  assert.match(html, /data-type="feedback"[^>]*>.*?Feedback/);
  assert.match(html, /data-origin="agent"[^>]*>.*?Saved by an agent/);
  assert.match(html, /title="Promoted to AGENTS\.md"/);
  assert.match(html, /<p class="memory-detail-description">Run reset-db\.ps1 with --seed-minimal/);
  assert.match(html, /<div class="memory-detail-body" data-view="read"><p class="memory-empty">This memory has no text\.<\/p><\/div>/);
  assert.deepEqual([...html.matchAll(/<dt>([^<]+)<\/dt>/g)].map(match => match[1]), ["Id", "Created", "Changed", "Learned in"]);
  assert.match(html, /<dd><code>feedback-seed-minimal-a1b2<\/code><\/dd>/);
  assert.match(html, /<dd title="s1\ns2">2 sessions<\/dd>/);
  assert.equal(render(createElement(MemoryDetail, { item: memory({ body: "" }) })).includes("memory-detail-actions"), false, "without actions, their place is left out");
});

test("every setting of [memory] is in the catalog of Settings, read only for agents, within the bounds the page checks", () => {
  const ids = ["enabled", "default_session_mode", "index_max_lines", "index_max_bytes", "auto_recall", "auto_recall_max_items", "ignore_external_context", "trusted_mcp_servers",
    "auto_extract", "extract_idle_minutes", "extract_min_turns", "auto_consolidate", "consolidate_min_hours", "consolidate_min_sessions", "allow_cross_provider_background",
    "max_background_runs_per_day"];
  const camel = (id: string) => id.replace(/_(\w)/g, (_match, letter: string) => letter.toUpperCase());
  for (const id of ids) {
    const entry = builtInSettings.find(candidate => candidate.id === `memory.${id}`);
    assert.ok(entry, `memory.${id} is declared`);
    assert.deepEqual([entry.page, entry.agents, entry.owner, entry.writable], ["memory", "read", "host", true], id);
    // What an empty profile reads is what the page shows without a configuration file.
    assert.deepEqual(entry.defaultValue, id === "trusted_mcp_servers" ? [] : settings[camel(id) as keyof MemorySettingsDto], `${id} default`);
    const bounds = (settingBounds as Record<string, readonly [number, number]>)[camel(id)];
    if (bounds) assert.deepEqual([entry.minimum, entry.maximum], bounds, `${id} bounds`);
  }
  // The page draws a field for each of them, found by the search of Settings through its id.
  const html = render(createElement(MemoryControls, { overview, settings, busy: false, onSave: never }));
  for (const id of ids) assert.ok(html.includes(`data-setting="memory.${id}"`), `the page has a field for memory.${id}`);
});

test("a number of [memory] is a whole number within its bounds", () => {
  assert.equal(settingNumber("indexMaxLines", "60"), 60);
  assert.equal(settingNumber("indexMaxLines", " 400 "), 400);
  for (const text of ["9", "401", "", "6.5", "-60", "sixty", "1e2", "0060000"]) assert.equal(settingNumber("indexMaxLines", text), null, text);
  // The bounds are the ones the host clamps to: 0 runs a day turns the work in the background off, and is kept.
  assert.deepEqual([settingBounds.indexMaxLines, settingBounds.extractMinTurns, settingBounds.maxBackgroundRunsPerDay], [[10, 400], [1, 50], [0, 200]]);
  assert.equal(settingNumber("maxBackgroundRunsPerDay", "0"), 0);
  assert.equal(settingNumber("maxBackgroundRunsPerDay", "201"), null);
  assert.equal(settingNumber("extractMinTurns", "50"), 50);
  assert.equal(settingNumber("indexMaxBytes", "32768"), 32768);
});

test("the meter of the index follows the fuller of its lines and its bytes, and says when memories are left out", () => {
  assert.deepEqual(snapshotUsage({ ...overview, snapshotBytes: 1536 }), { ratio: 0.25, state: "ok" });
  assert.deepEqual(snapshotUsage({ ...overview, snapshotLines: 30, snapshotBytes: 0 }), { ratio: 0.5, state: "ok" }, "the fuller of the two");
  assert.equal(snapshotUsage({ ...overview, snapshotLines: 50 }).state, "near");
  assert.equal(snapshotUsage({ ...overview, snapshotBytes: 6000 }).state, "near");
  assert.deepEqual(snapshotUsage({ ...overview, snapshotLines: 60, snapshotTruncated: true }), { ratio: 1, state: "full" });
  assert.deepEqual(snapshotUsage({ ...overview, snapshotMaxLines: 0, snapshotMaxBytes: 0 }), { ratio: 0, state: "ok" });
  assert.equal(formatBytes(900, "en"), "900 B");
  assert.equal(formatBytes(1843, "en"), "1.8 KiB");
  const html = render(createElement(MemoryControls, { overview: { ...overview, snapshotLines: 60, snapshotTruncated: true }, settings, projectName: "app", busy: false, onSave: never }));
  assert.match(html, /data-state="full"/);
  assert.match(html, /Index given to sessions of app/);
  assert.match(html, /60 \/ 60 lines · 1\.8 KiB \/ 6 KiB/);
  assert.match(html, /The index is full/);
  assert.match(render(createElement(MemoryControls, { overview, settings, projectName: null, busy: false, onSave: never })), /Space and user index/);
});

test("the page says why memory is not in use: everywhere, in the space, in the project", () => {
  assert.deepEqual(memoryDisabledReasons(overview), []);
  assert.deepEqual(memoryDisabledReasons({ ...overview, settings: { ...settings, enabled: false }, spaceEnabled: false, projectDisabled: true }), ["global", "space", "project"]);
  assert.deepEqual(memoryDisabledReasons({ ...overview, spaceEnabled: false }), ["space"]);
  assert.deepEqual(memoryDisabledReasons({ ...overview, projectDisabled: true }), ["project"]);
  // Off, the other settings cannot be changed, and the switch that turns memory on again can.
  const html = render(createElement(MemoryControls, { overview, settings: { ...settings, enabled: false }, busy: false, onSave: never }));
  assert.match(html, /id="settings-memory-enabled"(?![^>]*disabled)/);
  assert.match(html, /<select disabled="" id="settings-memory-mode">/);
});

test("a memory says its type, who wrote it and where it was promoted; its actions are the list's", () => {
  const html = render(createElement("ul", null, createElement(MemoryCard, { item: memory({ origin: "extracted", promotedTo: ".alta/rules/seed.md", sourceSessions: ["s1", "s2"] }), showScope: true,
    actions: createElement("button", null, "Act") })));
  assert.match(html, /data-memory-id="feedback-seed-minimal-a1b2"/);
  assert.match(html, /data-type="feedback"[^>]*>.*?Feedback/);
  assert.match(html, /data-origin="extracted"[^>]*>.*?Extracted/);
  assert.match(html, /class="[^"]*memory-scope[^"]*"/);
  assert.match(html, /title="Promoted to \.alta\/rules\/seed\.md"/);
  assert.match(html, /<time[^>]*dateTime="2026-12-05T08:30:00\.000Z"/i);
  assert.match(html, /<button>Act<\/button>/);
  assert.equal(html.includes("checkbox"), false, "a card has a check box only in a list that acts on several");
  assert.equal(html.includes("data-review-tier"), false, "only a memory that waits has a tier");
  // The text is one click away: it is not in the collapsed card.
  assert.equal(html.includes("--seed-minimal` when"), false);
  assert.equal(typeName("somethingNew", t), "somethingNew", "a type of a newer host is shown as it is");
});

test("what waits is routine only when the host says so, and a batch names each of its items and says what was not done", () => {
  assert.equal(reviewTierOf({ reviewTier: "routine" }), "routine");
  for (const reviewTier of ["needs_review", "Routine", "trusted", "", null, undefined]) assert.equal(reviewTierOf({ reviewTier }), "needs_review", String(reviewTier));
  const waiting = [memory({ id: "a", reviewTier: "routine" }), memory({ id: "b" }), memory({ id: "c", reviewTier: "needs_review" }), memory({ id: "d", reviewTier: "routine" }), memory({ id: "e", reviewTier: "newer" })];
  const tiers = byReviewTier(waiting);
  assert.deepEqual([tiers.routine.map(item => item.id), tiers.needs_review.map(item => item.id)], [["a", "d"], ["b", "c", "e"]], "each tier in the order of the host");
  assert.deepEqual(batchItems([memory({ id: "a", scope: "user" }), memory({ id: "b" })]), [{ scope: "user", id: "a", expectedRevision: null }, { scope: "project", id: "b", expectedRevision: null }],
    "the scope and the id, nothing of the text");
  assert.deepEqual(batchItems([memory({ id: "a", revision: "r7" }), { scope: "project", id: "p" }], true), [{ scope: "project", id: "a", expectedRevision: "r7" }, { scope: "project", id: "p", expectedRevision: null }],
    "bound to the revision each memory was shown with");
  // The paths of a rule compare as they are sent: spaces and empty patterns are not a change.
  assert.equal(rulePathsOf(" src/**/*.ts ,, docs/**  "), "src/**/*.ts, docs/**");
  assert.equal(rulePathsOf("src/**/*.ts,docs/**"), rulePathsOf("src/**/*.ts, docs/**, "));
  for (const text of ["", "  ", " , ,"]) assert.equal(rulePathsOf(text), null, JSON.stringify(text));
  assert.equal(batchFailureDetail([], "more"), null);
  const errors = Array.from({ length: 7 }, (_value, index) => ({ scope: "project", id: `m${index}`, errorMessage: `Reason ${index}.` }));
  assert.equal(batchFailureDetail(errors.slice(0, 2), "…and more."), "m0: Reason 0.\nm1: Reason 1.");
  assert.equal(batchFailureDetail(errors, "…and 2 more."), "m0: Reason 0.\nm1: Reason 1.\nm2: Reason 2.\nm3: Reason 3.\nm4: Reason 4.\n…and 2 more.");
});

test("a tier of a hundred that wait is one list: the routine rows checked for one button, the others unchecked with why each is read by itself", () => {
  const waiting = Array.from({ length: 120 }, (_value, index) => memory({ id: `waiting-${index}`, bucket: "pending", name: `Waiting ${index}`, origin: "extracted",
    reviewTier: index % 4 === 3 ? "needs_review" : "routine", reviewReason: index % 4 === 3 ? `Reason ${index}.` : "Additive project note from a clean session." }));
  const tiers = byReviewTier(waiting);
  const group = (tier: "routine" | "needs_review") => render(createElement(MemoryTriageGroup<MemoryRecordDto>, { tier, title: tier === "routine" ? "Ready to accept" : "Needs individual review", help: "Help.",
    items: tiers[tier], keyOf: item => item.id, busy: false, acceptAll: tier === "routine" ? "Accept all routine ({count})" : undefined, rejectQuestion: "Reject?", onAccept: never, onReject: never,
    children: (item, pick) => createElement(MemoryCard, { key: item.id, item, pick }) }));
  const routine = group("routine");
  assert.match(routine, /^<section class="memory-triage" data-review-tier="routine" aria-label="Ready to accept">/);
  assert.match(routine, /class="[^"]*memory-triage-count[^"]*"[^>]*>.*?90</);
  assert.match(routine, /90 of 90 selected/);
  assert.match(routine, /<button[^>]*class="[^"]*memory-triage-accept[^"]*"(?![^>]*disabled)[^>]*>.*?Accept all routine \(90\)/);
  assert.match(routine, /Reject selected \(90\)/);
  assert.equal(routine.match(/<li class="memory-item"[^>]*data-review-tier="routine"/g)?.length, 90);
  assert.equal(routine.match(/ checked=""/g)?.length, 91, "every row, and the box of them all");
  assert.equal(routine.includes("memory-review-reason"), false, "a routine row says why it is routine with its text, not on its line");
  assert.equal(routine.includes("Pass `--seed-minimal`"), false, "the text of a row is one click away");
  const review = group("needs_review");
  assert.match(review, /0 of 30 selected/);
  assert.match(review, /<button[^>]*class="[^"]*memory-triage-accept[^"]*"[^>]*disabled=""[^>]*>.*?Accept selected \(0\)/);
  assert.match(review, /<button[^>]*class="[^"]*memory-triage-reject[^"]*"[^>]*disabled=""/);
  assert.equal(review.match(/checked=""/g), null, "nothing is checked for the user");
  assert.deepEqual([...review.matchAll(/<p class="memory-review-reason" role="note">.*?<span>([^<]+)<\/span><\/p>/g)].map(match => match[1]).slice(0, 3), ["Reason 3.", "Reason 7.", "Reason 11."]);
  assert.match(review, /aria-label="Select Waiting 3"/);
  // A tier that holds nothing is not drawn.
  assert.equal(render(createElement(MemoryTriageGroup<MemoryRecordDto>, { tier: "routine", title: "Ready to accept", help: "Help.", items: [], keyOf: item => item.id, busy: false, onAccept: never, onReject: never,
    children: () => null })), "");
  // The banner says how many of each tier wait before its queue is opened.
  const banner = render(createElement(MemoryPendingBanner, { count: 120, items: waiting, busy: false, onAccept: never, onReject: never, onAcceptBatch: never, onRejectBatch: never }));
  assert.match(banner, /data-review-tier="routine"[^>]*>.*?Ready to accept · 90/);
  assert.match(banner, /data-review-tier="needs_review"[^>]*>.*?Needs individual review · 30/);
  assert.equal(banner.includes("memory-triage"), false, "the queue opens on Review");
});

test("hundreds of memories are put in an order and in groups, and what the page does not know comes last", () => {
  const types = ["feedback", "project", "user", "reference"], origins = ["agent", "extracted", "user", "imported"], scopes = ["project", "space", "user"];
  const many = Array.from({ length: 150 }, (_value, index) => memory({ id: `m${index}`, name: `Memory ${149 - index}`, type: types[index % 4], origin: origins[index % 4], scope: scopes[index % 3],
    created: new Date(Date.UTC(2026, 0, 1) + ((index * 7) % 150) * 86_400_000).toISOString(), modified: new Date(Date.UTC(2026, 6, 1) + index * 3_600_000).toISOString() }));
  const ids = (items: readonly MemoryRecordDto[]) => items.map(item => item.id);
  assert.deepEqual(ids(sortMemories(many, "updated", "en")).slice(0, 3), ["m149", "m148", "m147"]);
  assert.deepEqual(ids(sortMemories(many, "newest", "en")).slice(0, 2), ["m107", "m64"], "the last created first");
  assert.deepEqual(sortMemories(many, "name", "en").slice(0, 12).map(item => item.name).at(-1), "Memory 11", "numbers in a name count as numbers");
  const byType = sortMemories(many, "type", "en");
  assert.deepEqual([byType[0].type, byType[0].name, byType.at(-1)!.type], ["user", "Memory 3", "reference"], "the types in the order of the page, by name within one");
  assert.equal(sortMemories(many, "name", "en").length, 150);
  assert.deepEqual(ids(many).slice(0, 2), ["m0", "m1"], "the list of the host is left as it is");
  // Memories that compare equal keep the order they came in, and a date that cannot be read comes last.
  const same = [memory({ id: "a" }), memory({ id: "b", modified: "not a date" }), memory({ id: "c" })];
  assert.deepEqual(ids(sortMemories(same, "updated", "en")), ["a", "c", "b"]);

  assert.deepEqual(groupMemories(many, "none").map(group => [group.key, group.items.length]), [["", 150]]);
  assert.deepEqual(groupMemories([], "none"), []);
  assert.deepEqual(groupMemories(many, "type").map(group => [group.key, group.items.length]), [["user", 37], ["feedback", 38], ["project", 38], ["reference", 37]]);
  assert.deepEqual(groupMemories(many, "origin").map(group => group.key), ["user", "agent", "extracted", "imported"]);
  assert.deepEqual(groupMemories(many, "scope").map(group => [group.key, group.items.length]), [["project", 50], ["space", 50], ["user", 50]]);
  // A group keeps the order of the list it was made from.
  assert.deepEqual(ids(groupMemories(sortMemories(many, "updated", "en"), "scope")[0].items).slice(0, 2), ["m147", "m144"]);
  assert.deepEqual(groupMemories([memory({ type: "newer" }), memory({ type: "reference" }), memory({ type: "another" })], "type").map(group => group.key), ["reference", "another", "newer"]);
  assert.deepEqual([groupName("type", "feedback", t), groupName("origin", "extracted", t), groupName("scope", "space", t), groupName("type", "newer", t)], ["Feedback", "Extracted", "Space", "newer"]);
});

test("the pending banner counts what waits and draws nothing when nothing does", () => {
  assert.equal(render(createElement(MemoryPendingBanner, { count: 0, items: [], busy: false, onAccept: never, onReject: never, onAcceptBatch: never, onRejectBatch: never })), "");
  const one = render(createElement(MemoryPendingBanner, { count: 1, items: [memory({ bucket: "pending" })], busy: false, onAccept: never, onReject: never, onAcceptBatch: never, onRejectBatch: never }));
  assert.match(one, /1 memory waits for your review/);
  assert.match(one, /aria-expanded="false"[^>]*>.*?Review/);
  assert.equal(one.includes("Staging DB reset"), false, "the queue opens on Review");
  assert.match(render(createElement(MemoryPendingBanner, { count: 4, items: null, busy: false, onAccept: never, onReject: never, onAcceptBatch: never, onRejectBatch: never })), /4 memories wait for your review/);
});

test("a hygiene proposal shows its kind, what it concerns, why, and the text it proposes; the log holds no memory text", () => {
  const proposal: MemoryHygieneProposalDto = { id: "p1", scope: "project", kind: "merge", targetIds: ["feedback-a", "feedback-b"], proposedName: "Seed the staging DB minimally",
    proposedDescription: "One memory for both.", proposedBody: "Use --seed-minimal.", proposedType: "feedback", rationale: "Both say the same.", createdAt: "2026-12-06T09:00:00Z", status: "pending",
    reviewTier: "needs_review", reviewReason: "Modifies or supersedes a user-authored memory." };
  const html = render(createElement(MemoryHygienePanel, { proposals: [proposal, { ...proposal, id: "p2", kind: "normalize_date", proposedName: null, proposedBody: null, proposedDescription: null, reviewTier: "routine", reviewReason: null },
    { ...proposal, id: "p3", kind: "archive_stale", reviewTier: "newer", reviewReason: null }],
    log: [{ timestamp: "2026-12-06T09:00:00Z", kind: "consolidate", scopeKey: "project:github.com/acme/app", outcome: "ok", summary: "2 proposals.", sessionId: null, memoriesAdded: 0, proposalsCreated: 2 },
      { timestamp: "2026-12-05T09:00:00Z", kind: "extract", scopeKey: "project:github.com/acme/app", outcome: "skipped", summary: "Not idle.", sessionId: "s1", memoriesAdded: 0, proposalsCreated: 0 }],
    busy: false, available: true, hasProject: true, onRun: never, onAccept: never, onReject: never, onAcceptBatch: never, onRejectBatch: never }));
  assert.match(html, /data-proposal-kind="merge"/);
  assert.match(html, /data-kind="merge"[^>]*>.*?Merge/);
  assert.match(html, /Normalize a date/);
  assert.match(html, /Both say the same\./);
  assert.match(html, /<code>feedback-a<\/code><code>feedback-b<\/code>/);
  assert.match(html, /<pre[^>]*>Use --seed-minimal\.<\/pre>/);
  // The routine cleanups first, applied by one button; the others, and a tier the page does not know, are read one by one and say why.
  assert.deepEqual([...html.matchAll(/<section class="memory-triage" data-review-tier="(\w+)" aria-label="([^"]+)">/g)].map(match => `${match[1]}=${match[2]}`), ["routine=Routine cleanups", "needs_review=Needs individual review"]);
  assert.deepEqual([...html.matchAll(/<li class="memory-proposal" data-proposal-id="(\w+)" data-proposal-kind="\w+" data-review-tier="(\w+)">/g)].map(match => `${match[1]}=${match[2]}`), ["p2=routine", "p1=needs_review", "p3=needs_review"]);
  assert.match(html, /Apply all routine \(1\)/);
  assert.match(html, /Accept selected \(0\)/);
  assert.deepEqual([...html.matchAll(/<p class="memory-review-reason" role="note">.*?<span>([^<]+)<\/span><\/p>/g)].map(match => match[1]), ["Modifies or supersedes a user-authored memory."]);
  assert.match(html, /<details class="memory-proposal-text"><summary>Proposed text/, "the text a proposal would write is one click away");
  assert.match(html, /Run hygiene check now/);
  assert.match(html, /Hygiene check/); assert.match(html, /Extraction/);
  assert.match(html, /data-outcome="skipped"/);
  // Without memory here, a check cannot be started.
  assert.match(render(createElement(MemoryHygienePanel, { proposals: [], log: [], busy: false, available: false, hasProject: false, onRun: never, onAccept: never, onReject: never, onAcceptBatch: never, onRejectBatch: never })),
    /<button[^>]*class="[^"]*memory-hygiene-run[^"]*"[^>]*disabled/);
});

test("a refused save says why in the words of the page", () => {
  assert.equal(saveFailure("secret_detected"), "This looks like a secret, so it was not saved.");
  assert.equal(saveFailure("secret_store_unavailable"), "The memory could not be checked for secrets, so it was not saved.");
  assert.equal(saveFailure("revision_conflict"), "This memory changed on disk since it was opened. Close, reload and edit it again.");
  assert.equal(saveFailure("ui_automation_active"), "An agent is driving this window: make this change once it has stopped.");
  assert.equal(saveFailure("something_new"), "The memory could not be saved.");
  assert.deepEqual(promotionTargets.map(target => [target.value, target.rule]), [["agents", false], ["claude", false], ["alta-rule", true], ["claude-rule", true]]);
});

test("the memory mode of a session says what applies when it is not what was asked", () => {
  const state = (values: Partial<SessionMemoryState>): SessionMemoryState => ({ key: "k", requested: "read_write", effective: "read_write", confidential: false, tainted: false,
    sandboxed: false, pendingOnly: false, projectOnly: false, ...values });
  assert.equal(sessionMemoryNote(state({}), t), null);
  assert.deepEqual(sessionMemoryNote(state({ confidential: true, effective: "off" }), t), { text: "Private session: memory is off, whatever is chosen here.", lock: true });
  assert.match(sessionMemoryNote(state({ effective: "read_only" }), t)?.text ?? "", /^Read only applies here/);
  // Reading outside text does not show a warning under Read & learn.
  assert.equal(sessionMemoryNote(state({ tainted: true, pendingOnly: true }), t), null);
  assert.equal(sessionMemoryNote(state({ tainted: true }), t), null);
  assert.equal(sessionMemoryNote(state({ tainted: true, requested: "off", effective: "off" }), t), null);
  assert.deepEqual(sessionMemoryNote(state({ sandboxed: true, pendingOnly: true, projectOnly: true }), t), { text: "Sandboxed session: what it wants to remember waits for your review, for its project only.", lock: false });
  assert.deepEqual(sessionMemoryNote(state({ sandboxed: true, projectOnly: true, requested: "read_only", effective: "read_only" }), t), { text: "Sandboxed session: it reads the memories of its project only.", lock: false });
  assert.equal(sessionMemoryNote(state({ sandboxed: true, projectOnly: true, requested: "off", effective: "off" }), t), null);
  assert.equal(modeName("read_write", t), "Read & learn");
  // Forgetting says what was moved, that nothing could be, or why nothing was.
  assert.deepEqual(forgetNotice({ status: "ok", removedCount: 3 }, t), { text: "3 memories of this session were moved to the Trash.", intent: "success" });
  assert.deepEqual(forgetNotice({ status: "ok", removedCount: 1 }, t), { text: "1 memory of this session was moved to the Trash.", intent: "success" });
  assert.deepEqual(forgetNotice({ status: "ok", removedCount: 0 }, t), { text: "No eligible memories were moved.", intent: "none" });
  assert.deepEqual(forgetNotice({ status: "not_found", removedCount: 0 }, t), { text: "This session is no longer known: nothing was forgotten.", intent: "warning" });
  assert.deepEqual(forgetNotice({ status: "disabled_or_readonly", removedCount: 0 }, t), { text: "Memory is off or read only for this session: nothing was moved.", intent: "warning" });
  assert.equal(forgetNotice({ status: "ui_automation_active", removedCount: 0 }, t).text, "An agent is driving this window: make this change once it has stopped.");
  assert.equal(forgetNotice({ status: "ui_automation_active", removedCount: 0, errorMessage: 'Session "UI Check" is driving this window with UI tools.' }, t).text, 'Session "UI Check" is driving this window with UI tools.');
  assert.equal(forgetNotice(null, t).text, "The memories of this session were not forgotten (no_answer).");

  const html = render(createElement(SessionMemoryModeSelect, { id: "composer-memory-s", state: state({ tainted: true, sandboxed: true, pendingOnly: true, projectOnly: true }), onChange: never, onForget: never, onOpenSettings: never }));
  assert.match(html, /<select[^>]*id="composer-memory-s"/);
  assert.match(html, /data-tainted="true" data-sandboxed="true" data-pending-only="true" data-project-only="true"/);
  assert.deepEqual([...html.matchAll(/<option value="(\w+)"[^>]*>([^<]+)</g)].map(match => `${match[1]}=${match[2]}`), ["read_write=Read &amp; learn", "read_only=Read only", "off=Off"]);
  assert.match(html, /Forget memories from this session/);
  assert.match(html, /Open Memory/);
  const confidential = render(createElement(SessionMemoryModeSelect, { id: "m", state: state({ confidential: true, effective: "off" }), onChange: never }));
  assert.match(confidential, /<select[^>]*disabled/);
  assert.match(confidential, /data-confidential="true"/);
  assert.equal(confidential.includes("Forget memories"), false, "without the action, the button is left out");
  // Off says that what was already read stays in the conversation, except in a draft before its first turn.
  assert.match(render(createElement(SessionMemoryModeSelect, { id: "m", state: state({ requested: "off", effective: "off" }), onChange: never })), /start a new session to leave it behind/);
  assert.doesNotMatch(render(createElement(SessionMemoryModeSelect, { id: "m", state: state({ requested: "off", effective: "off" }), draft: true, onChange: never })), /start a new session to leave it behind/);
});

test("a prompt carries what the host said of memory, and the note is a link to Settings > Memory", () => {
  assert.deepEqual(readMemoryNote({ mode: "read_only", recalled: 2 }), { mode: "read_only", recalled: 2 });
  assert.deepEqual(readMemoryNote({ mode: null, recalled: 1 }), { mode: null, recalled: 1 });
  for (const value of [null, undefined, "off", {}, { mode: "", recalled: 0 }, { mode: 3, recalled: "2" }]) assert.equal(readMemoryNote(value), undefined);

  const entry = (values: Partial<HistoryEntry>): HistoryEntry => ({ offset: "1", sessionId: "session", providerId: "provider", runId: "run", activityId: null, contentId: "c", parentActivityId: null,
    interactionId: null, sourceSessionId: null, prompt: null, eventType: "contentCompleted", kind: "User", name: null, phase: null, text: "Reset the staging database.",
    timestamp: "2026-12-07T09:00:00Z", details: null, textTruncated: false, detailsTruncated: false, bodyOmitted: false, files: null, tool: null, images: null, ...values });
  const [noted, plain, assistant] = buildTimelineItems([entry({ memory: { mode: "off", recalled: 0 } }), entry({ offset: "2" }),
    entry({ offset: "3", kind: "Assistant", memory: { mode: "off", recalled: 0 } })]);
  assert.deepEqual(noted.memoryNote, { mode: "off", recalled: 0 });
  assert.equal(plain.memoryNote, undefined);
  assert.equal(assistant.memoryNote, undefined, "only a prompt carries the note");

  const note = createElement(MemoryNoteLine, { note: { mode: "read_only", recalled: 3 } });
  const linked = render(createElement(OpenMemorySettingsContext.Provider, { value: () => { } }, note));
  assert.match(linked, /^<button type="button" class="memory-note" data-memory-mode="read_only" data-memory-recalled="3" title="Open Memory in Settings">/);
  assert.match(linked, /<span>Memory: Read only<\/span><span>3 memories recalled<\/span>/);
  assert.match(render(note), /^<span class="memory-note"/, "a timeline that opens no settings shows the note as text");
  assert.match(render(createElement(MemoryNoteLine, { note: { mode: null, recalled: 1 } })), /<span>1 memory recalled<\/span>/);
});

test("a call of alta memory is recognized, whatever names the tool, and links to Settings where the window has them", () => {
  for (const [tool, command] of [["alta", "memory save --scope project --type feedback"], ["alta", "alta memory list"], ["mcp__codealta__alta", "memory search staging"],
    ["shell_command", "alta memory read feedback-a"], ["Bash", "  alta.exe memory list --scope all"], ["alta", "memory"]])
    assert.equal(isMemoryCommand(tool, command), true, `${tool}: ${command}`);
  for (const [tool, command] of [["alta", "session list"], ["alta", "memoryless"], ["shell_command", "memory list"], ["shell_command", "echo alta memory list"], ["alta", null], [null, "alta memoryx"]])
    assert.equal(isMemoryCommand(tool, command), false, `${tool}: ${command}`);
  assert.equal(render(createElement(MemorySettingsLink, { label: "Memory" })), "", "nothing is drawn where no settings open");
  assert.match(render(createElement(OpenMemorySettingsContext.Provider, { value: () => { } }, createElement(MemorySettingsLink, { label: "Memory", title: "Open Memory in Settings" }))),
    /^<button type="button" class="memory-link" title="Open Memory in Settings">/);
});

test("the receipts of a system prompt are read as the host sends them and shown with what did not reach the model first", async () => {
  const sent = [{ displayPath: "AGENTS.md", kind: "shared", status: "loaded", reason: null, bytes: 5120 },
    { displayPath: "CLAUDE.md", kind: "shared", status: "delegated", reason: "native Claude Code loader", bytes: 0 },
    { displayPath: ".alta/rules/tests.md", kind: "scoped_rule", status: "loaded", reason: "src/**/*.test.ts", bytes: 16 },
    { displayPath: "~/secrets/.env", kind: "import", status: "blocked", reason: "protected sensitive file", bytes: 0 },
    { displayPath: "docs/huge.md", kind: "rule", status: "skipped", reason: "exceeds 262144 byte limit", bytes: 0 },
    { displayPath: "docs/long.md", kind: "import", status: "truncated", reason: "cut to 65536 bytes", bytes: 65536 },
    { displayPath: "", kind: "rule", status: "loaded" }, { kind: "rule", status: "loaded" }, null, "AGENTS.md"];
  const receipts = readPromptReceipts(sent);
  assert.equal(receipts.length, 6, "an entry that is no receipt is left out");
  assert.deepEqual(receipts[3], { path: "~/secrets/.env", kind: "import", status: "blocked", reason: "protected sensitive file", bytes: 0 });
  assert.deepEqual(readPromptReceipts(undefined), []);
  assert.deepEqual(receiptCounts(receipts), [{ status: "blocked", count: 1 }, { status: "skipped", count: 1 }, { status: "truncated", count: 1 }, { status: "delegated", count: 1 }, { status: "loaded", count: 2 }]);

  const html = render(createElement(SystemPromptReceipts, { receipts }));
  assert.match(html, /^<details class="prompt-receipts" open="" data-receipts="6">/, "a blocked file opens the list");
  assert.match(html, /<strong>Instruction files<\/strong>/);
  assert.deepEqual([...html.matchAll(/<li class="prompt-receipt" data-status="(\w+)" data-kind="(\w+)">/g)].map(match => `${match[1]}:${match[2]}`),
    ["loaded:shared", "delegated:shared", "loaded:scoped_rule", "blocked:import", "skipped:rule", "truncated:import"]);
  // A file cut to its limit says so in the words of the page, in every language.
  assert.match(html, /<span data-status="truncated" class="[^"]*bp6-intent-warning[^"]*"><span[^>]*>1 · Truncated</);
  assert.match(render(createElement(SystemPromptReceipts, { receipts: receipts.filter(receipt => receipt.status === "truncated") }), "fr"), /1 · Tronqué/);
  assert.match(html, /Left to the provider<\/span><\/span><code class="prompt-receipt-path" title="CLAUDE\.md"><bdi>CLAUDE\.md<\/bdi><\/code><span class="prompt-receipt-kind">Project instructions<\/span><span class="prompt-receipt-reason" title="native Claude Code loader">native Claude Code loader<\/span>/);
  assert.match(html, /<span class="prompt-receipt-size">5 KiB<\/span>/);
  assert.match(html, /<span class="prompt-receipt-size">16 B<\/span>/);
  assert.equal(render(createElement(SystemPromptReceipts, { receipts: [] })), "");
  assert.doesNotMatch(render(createElement(SystemPromptReceipts, { receipts: receipts.filter(receipt => receipt.status !== "blocked") })), /<details[^>]* open/);

  // The reader of the window keeps them with the record it reads.
  const text = (value: string) => ({ text: value, length: value.length, more: false });
  const reader = createSystemPromptCache(async () => ({ status: "ok", text: null, change: null, prompt: { changed: false, hash: "H", name: "Default", sourcePath: null,
    timestamp: "2026-12-07T09:00:00Z", totalTokens: 10, systemTokens: 4, developerTokens: 6, applied: true, lossy: false, system: text("S"), developer: text("D"), previous: null,
    change: null, receipts: sent } })).reader("epoch", "session");
  const read = await reader.read("10");
  assert.equal(read.status, "ready");
  assert.deepEqual(read.status === "ready" && read.record.receipts.map(receipt => receipt.status), ["loaded", "delegated", "loaded", "blocked", "skipped", "truncated"]);
});

test("a Claude Code provider says who loads its instruction files and who keeps its memory; another type sends neither", () => {
  const claude = { key: "claude", type: "claude-code", enabled: true, displayName: null, effectiveName: "Claude Code", model: null, reasoningEffort: null, apiUrl: null, effectiveApiUrl: null,
    apiKeyEnv: null, hasApiKey: false, defaults: { displayName: "Claude Code", model: null, reasoningEffort: null, apiUrl: null, apiKeyEnv: null }, icon: null, color: null,
    anthropicApiKey: null, permissionMode: null, configDir: null, command: null, environment: null, modelsOrder: null, disableClaudeMds: true, useNativeMemory: null };
  const form = providerForm(claude, null, ["claude-code"]);
  assert.deepEqual([form.disableClaudeMds, form.useNativeMemory], [true, false]);
  assert.deepEqual([providerEdit(form).disableClaudeMds, providerEdit(form).useNativeMemory], [true, false]);
  assert.equal(providerFormDirty({ ...form, useNativeMemory: true }, form), true);
  assert.equal(providerEdit({ ...form, useNativeMemory: true }).useNativeMemory, true);
  const other = providerEdit({ ...form, type: "anthropic" });
  assert.deepEqual([other.disableClaudeMds, other.useNativeMemory], [null, null], "the file of another type is left as it is");
  assert.deepEqual([providerForm(null, null, ["claude-code"]).disableClaudeMds, providerForm(null, null, ["claude-code"]).useNativeMemory], [false, false]);
});

test("the texts of memory are in every language, and Memory is no longer the word of the memory of a computer", () => {
  for (const key of Object.keys(memoryMessages)) {
    assert.ok(key in messages, key);
    for (const locale of locales) assert.ok(translate(locale, key as keyof typeof messages).trim(), `${locale}: ${key}`);
  }
  assert.equal(translate("de", "Memory"), "Gedächtnis");
  assert.equal(translate("zh-CN", "Memory"), "记忆");
  assert.equal(translate("de", "System memory"), "Arbeitsspeicher");
  assert.match(render(createElement(MemoryPendingBanner, { count: 2, items: null, busy: false, onAccept: never, onReject: never, onAcceptBatch: never, onRejectBatch: never }), "fr"), /2 souvenirs attendent votre revue/);
});
