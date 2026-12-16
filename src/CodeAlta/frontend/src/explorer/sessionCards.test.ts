import assert from "node:assert/strict";
import test from "node:test";
import type { WorkspaceProject, WorkspaceSession } from "#neoastra";
import type { Label } from "../labels/labels";
import { compactSessionTime } from "../sessionTime";
import {
  ancestorChainOf,
  buildFlattenedCardFeed,
  cardProjectAndLabels,
  cardShowsDistinctModelIcon,
  countCardFeedRoots,
  formatCardModelName,
  formatCardReasoning,
  resolveCardState,
  type SessionLiveFlags,
} from "./sessionCards";

const session = (id: string, over: Partial<WorkspaceSession> = {}): WorkspaceSession => ({
  id,
  title: over.title ?? id,
  fullTitle: over.title ?? id,
  fullTitleTruncated: false,
  parentSessionId: null,
  scopeKind: over.projectId === null ? "global" : "project",
  projectId: "p1",
  lineageIssue: null,
  createdAt: null,
  workspacePath: "/p1",
  providerKey: "claude-code",
  updatedAt: "2026-12-06T12:00:00Z",
  messageCount: null,
  automationId: null,
  worktreePath: null,
  worktreeRoot: null,
  worktreeName: null,
  worktreeMissing: false,
  forkedFromSessionId: null,
  forkedFromTitle: null,
  forkKind: null,
  forkTurnCount: 0,
  rewindCount: 0,
  spaceId: null,
  archived: false,
  archivedAt: null,
  ...over,
});

const label = (id: string, name: string, color: string | null = "#4c90f0", icon: string | null = null): Label => ({
  id, name, description: null, icon, color, order: 0, parent: null, favorite: false, space: "default", projectIds: [],
});

const idle: SessionLiveFlags = { waiting: false, running: false, failed: false, background: 0, unread: false };

test("resolveCardState orders attention priority: waiting > running > failed > background > idle", () => {
  assert.equal(resolveCardState({ ...idle, waiting: true, running: true, failed: true }), "waiting");
  assert.equal(resolveCardState({ ...idle, running: true, failed: true }), "running");
  assert.equal(resolveCardState({ ...idle, failed: true, background: 2 }), "failed");
  assert.equal(resolveCardState({ ...idle, background: 1 }), "background");
  assert.equal(resolveCardState(idle), "idle");
});

test("buildFlattenedCardFeed orders all sessions by most recent activity across projects & Chats and respects calm held order", () => {
  const chatIdleNewest = session("chat-new", { projectId: null, scopeKind: "global", updatedAt: "2026-12-06T12:10:00Z" });
  const projARunning = session("pA-run", { projectId: "pA", updatedAt: "2026-12-06T11:00:00Z" });
  const projBWaiting = session("pB-wait", { projectId: "pB", updatedAt: "2026-12-06T11:30:00Z" });
  const projAOld = session("pA-old", { projectId: "pA", updatedAt: "2026-12-06T09:00:00Z" });

  const flags: Record<string, SessionLiveFlags> = {
    "pA-run": { ...idle, running: true },
    "pB-wait": { ...idle, waiting: true },
  };
  const feed = buildFlattenedCardFeed([projAOld, chatIdleNewest, projARunning, projBWaiting], {
    lineageSessions: [],
    flagsOf: s => flags[s.id] ?? idle,
    collapsed: () => true,
    activeSessionId: null,
    limit: 20,
    subLimit: 6,
    extraSub: () => 0,
  });

  assert.equal(feed.activeRoots, 2);
  assert.deepEqual(
    feed.shownRootIds,
    ["chat-new", "pB-wait", "pA-run", "pA-old"],
    "all sessions across projects and Chats appear in most-recent-first order",
  );

  // When a previously shown order is held, updating timestamps does not jump cards until calm order settles.
  const held = new Map(feed.shownRootIds.map((id, i) => [id, i]));
  const updatedRun = { ...projARunning, updatedAt: "2026-12-06T12:15:00Z" };
  const heldFeed = buildFlattenedCardFeed([projAOld, chatIdleNewest, updatedRun, projBWaiting], {
    lineageSessions: [],
    flagsOf: s => flags[s.id] ?? idle,
    collapsed: () => true,
    activeSessionId: null,
    limit: 20,
    subLimit: 6,
    extraSub: () => 0,
    held,
  });
  assert.deepEqual(heldFeed.shownRootIds, ["chat-new", "pB-wait", "pA-run", "pA-old"], "held order stays steady");
  assert.deepEqual(heldFeed.latestRootIds, ["pA-run", "chat-new", "pB-wait", "pA-old"], "latest order records the pending move");
  assert.deepEqual(heldFeed.shownIds, ["chat-new", "pB-wait", "pA-run", "pA-old"]);
  assert.deepEqual(heldFeed.latestIds, ["pA-run", "chat-new", "pB-wait", "pA-old"]);

  // An idle older session that was previously held beyond `limit` and receives a newer updatedAt must appear in latestRootIds/latestIds so calmOrder settles to surface it.
  const limited = {
    lineageSessions: [],
    flagsOf: () => idle,
    collapsed: () => true,
    activeSessionId: null,
    limit: 2,
    subLimit: 6,
    extraSub: () => 0,
  };
  const before = buildFlattenedCardFeed([projAOld, chatIdleNewest, projBWaiting], limited);
  const limitedHeld = new Map(before.shownIds.map((id, rank) => [id, rank]));
  const revivedOld = { ...projAOld, updatedAt: "2026-12-06T13:00:00Z" };
  const revivedFeed = buildFlattenedCardFeed([revivedOld, chatIdleNewest, projBWaiting], { ...limited, held: limitedHeld });
  assert.deepEqual(revivedFeed.shownRootIds, ["chat-new", "pB-wait"]);
  assert.deepEqual(revivedFeed.latestRootIds, ["pA-old", "chat-new"], "revived session beyond limit enters latestRootIds");
  assert.deepEqual(revivedFeed.latestIds, ["pA-old", "chat-new", "pB-wait"]);
});

test("calm ranks survive child pagination without treating revived cards as new insertions", () => {
  const options = {
    lineageSessions: [], flagsOf: () => idle, collapsed: () => false, activeSessionId: null,
    limit: 1, subLimit: 1, extraSub: () => 0,
  };
  const old = "2026-12-05T00:00:00Z", fresh = "2026-12-07T00:00:00Z";
  const cards = (updatedAt: string) => [
    session("parent"),
    session("child", { parentSessionId: "parent" }), session("hidden-child", { parentSessionId: "parent", updatedAt }),
  ];
  const first = buildFlattenedCardFeed(cards(old), options);
  const held = new Map(first.shownIds.map((id, rank) => [id, rank]));
  const next = buildFlattenedCardFeed(cards(fresh), { ...options, held });
  assert.deepEqual(next.entries.flatMap(e => e.kind === "card" ? [e.session.id] : []), ["parent", "child"]);
  assert.notDeepEqual(next.shownIds, next.latestIds, "the calm timer must see the pending move");
  const settled = buildFlattenedCardFeed(cards(fresh), options);
  assert.deepEqual(settled.shownIds, next.latestIds);
  assert.deepEqual(settled.shownRootIds, ["parent"]);
  assert.deepEqual(settled.entries.flatMap(e => e.kind === "card" ? [e.session.id] : []), ["parent", "hidden-child"]);
});

test("buildFlattenedCardFeed nests cross-project sub-sessions, reconciles unseen waiting/running descendants, and marks sub-sessions non-top-level", () => {
  const root = session("root", { projectId: "p1", updatedAt: "2026-12-06T10:00:00Z" });
  const sameProjChild = session("c1", { projectId: "p1", parentSessionId: "root", updatedAt: "2026-12-06T11:00:00Z" });
  const crossProjChild = session("c2", { projectId: "p2", parentSessionId: "root", updatedAt: "2026-12-06T11:05:00Z" });
  const orphanChild = session("orphan", { projectId: "p1", parentSessionId: "archived-parent", updatedAt: "2026-12-06T09:00:00Z" });
  const archivedParent = session("archived-parent", { projectId: "p1", archived: true, title: "Old Parent" });

  const flags: Record<string, SessionLiveFlags> = {
    c1: { ...idle, running: true },
  };

  // Collapsed by default: root surfaces c1 (running) + unseen waiting grandchild from waitingBelow.
  const collapsedFeed = buildFlattenedCardFeed([root, sameProjChild, crossProjChild, orphanChild], {
    lineageSessions: [root, sameProjChild, crossProjChild, orphanChild, archivedParent],
    flagsOf: s => flags[s.id] ?? idle,
    waitingBelow: new Map([["root", [{ sessionId: "omitted-grandchild" }]]]),
    collapsed: () => true,
    activeSessionId: null,
    limit: 20,
    subLimit: 6,
    extraSub: () => 0,
  });

  const rootCard = collapsedFeed.entries.find(e => e.kind === "card" && e.session.id === "root");
  assert.ok(rootCard && rootCard.kind === "card");
  assert.equal(rootCard.isTopLevel, true);
  assert.equal(rootCard.collapsed, true);
  assert.equal(rootCard.subSessions?.activeCount, 1);
  assert.equal(rootCard.subSessions?.waitingCount, 1, "unseen waiting grandchild from activity ancestry is included");
  assert.equal(rootCard.subSessions?.directCount, 3);

  const orphanCard = collapsedFeed.entries.find(e => e.kind === "card" && e.session.id === "orphan");
  assert.ok(orphanCard && orphanCard.kind === "card");
  assert.equal(orphanCard.isTopLevel, false, "cross-scope / archived-parent sub-session is never treated as top-level");
  assert.equal(orphanCard.parentElsewhere?.id, "archived-parent");

  // Expanded: cross-project child knows it has a different project than parent; rails connect siblings cleanly.
  const expandedFeed = buildFlattenedCardFeed([root, sameProjChild, crossProjChild], {
    lineageSessions: [root, sameProjChild, crossProjChild],
    flagsOf: s => flags[s.id] ?? idle,
    collapsed: () => false,
    activeSessionId: null,
    limit: 20,
    subLimit: 6,
    extraSub: () => 0,
  });
  const cards = expandedFeed.entries.filter(e => e.kind === "card");
  assert.deepEqual(cards.map(c => [c.session.id, c.depth, c.sameProjectAsParent, c.guide.hasNextSibling]), [
    ["root", 0, false, false],
    ["c2", 1, false, true],
    ["c1", 1, true, false],
  ]);
});

test("buildFlattenedCardFeed filters across project/labels and computes summary from matching children", () => {
  const root = session("root", { title: "Main task" });
  const matchChild = session("c-match", { parentSessionId: "root", title: "Fix parser bug" });
  const otherChild = session("c-other", { parentSessionId: "root", title: "Unrelated cleanup" });

  const feed = buildFlattenedCardFeed([root, matchChild, otherChild], {
    lineageSessions: [root, matchChild, otherChild],
    flagsOf: () => idle,
    collapsed: () => false,
    activeSessionId: null,
    limit: 20,
    subLimit: 6,
    extraSub: () => 0,
    filterWords: ["parser"],
  });
  const cards = feed.entries.filter(e => e.kind === "card");
  assert.deepEqual(cards.map(c => c.session.id), ["root", "c-match"]);
  assert.equal(cards[0].subSessions?.directCount, 1, "filtered summary counts only matching children");
});

test("ancestorChainOf returns root-first ancestors safely even on cycles", () => {
  const root = session("root");
  const mid = session("mid", { parentSessionId: "root" });
  const leaf = session("leaf", { parentSessionId: "mid" });
  assert.deepEqual(ancestorChainOf([root, mid, leaf], "leaf"), ["root", "mid"]);
  assert.deepEqual(ancestorChainOf([root, mid, leaf], "root"), []);

  const cycA = session("a", { parentSessionId: "b" });
  const cycB = session("b", { parentSessionId: "a" });
  assert.deepEqual(ancestorChainOf([cycA, cycB], "a"), ["b"]);
});

test("cardProjectAndLabels folds matching project label into project accent and keeps distinct labels", () => {
  const codeAlta: WorkspaceProject = { id: "p1", name: "CodeAlta", path: "/code/CodeAlta", archived: false };
  const markdig: WorkspaceProject = { id: "p2", name: "markdig", path: "/code/markdig", archived: false };
  const lCodeAlta = label("l1", "CodeAlta", "#9881f3", "code");
  const lParsers = label("l2", "Parsers", "#32a467", "braces");
  const lFeature = label("l3", "feature", "#4c90f0", "sparkles");

  const same = cardProjectAndLabels(codeAlta, [lCodeAlta], [lFeature]);
  assert.equal(same.projectName, "CodeAlta");
  assert.equal(same.projectColor, "#9881f3");
  assert.equal(same.projectLabelIcon, "code");
  assert.deepEqual(same.labels.map(c => [c.label.name, c.kind]), [["feature", "session"]], "matching project label is not duplicated as a pill");
  assert.equal(same.accentColor, "#4c90f0", "session label color takes precedence for card accent");
  assert.deepEqual(same.stripColors, ["#4c90f0", "#9881f3"], "strip colors include session label first then project label");

  const distinct = cardProjectAndLabels(markdig, [lParsers], []);
  assert.equal(distinct.projectName, "markdig");
  assert.equal(distinct.projectColor, null, "folder icon stays neutral when project label is shown as a separate pill");
  assert.deepEqual(distinct.labels.map(c => [c.label.name, c.kind]), [["Parsers", "project"]]);
  assert.equal(distinct.accentColor, "#32a467");
  assert.deepEqual(distinct.stripColors, ["#32a467"]);

  const capped = cardProjectAndLabels(
    markdig,
    [lParsers, label("l4", "Extra", "#d9822b"), label("l5", "Dup", "#32a467")],
    [lFeature, label("l6", "Urgent", "#db3737")],
  );
  assert.deepEqual(capped.stripColors, ["#4c90f0", "#db3737", "#32a467"], "strip colors deduplicate and cap at 3");
});

test("countCardFeedRoots counts top-level sessions and matching roots when filtering", () => {
  const r1 = session("r1", { title: "Alpha root" });
  const c1 = session("c1", { parentSessionId: "r1", title: "Sub parser" });
  const r2 = session("r2", { title: "Beta root" });
  assert.deepEqual(countCardFeedRoots([r1, c1, r2]), { total: 2, matched: 2 });
  assert.deepEqual(countCardFeedRoots([r1, c1, r2], { filterWords: ["parser"] }), { total: 2, matched: 1 });
});

test("formatCardModelName, formatCardReasoning, and cardShowsDistinctModelIcon work cleanly", () => {
  assert.equal(formatCardModelName("claude-opus-5-5-20260115"), "Opus 5.5");
  assert.equal(formatCardModelName("anthropic/claude-sonnet-4-5-20250929"), "Sonnet 4.5");
  assert.equal(formatCardModelName("gpt-6.2-astra"), "GPT-6.2 Astra");
  assert.equal(formatCardModelName("gemini-4-neon"), "Gemini 4 Neon");
  assert.equal(formatCardModelName("Qwen3.8-27B-GGUF:Q4_K_XL"), "Qwen 3.8 27B");
  assert.equal(formatCardModelName("gemma-4-E2B-it-GGUF:Q4_K_XL"), "Gemma 4 E2B it");
  assert.equal(formatCardReasoning("XHigh"), "xhigh");
  assert.equal(formatCardReasoning("none"), null);
  assert.equal(cardShowsDistinctModelIcon({ icon: "claudecode" }, "claude-opus-5.5"), true);
  assert.equal(cardShowsDistinctModelIcon({ icon: "gemini" }, "gemini-4-neon"), false);
});

test("compactSessionTime formats uniform short durations, localizes, and clamps future timestamps", () => {
  const now = Date.parse("2026-12-06T12:00:00Z");
  assert.equal(compactSessionTime("2026-12-06T12:00:25Z", "en", now).label, "now", "future timestamp clamps to now");
  assert.equal(compactSessionTime("2026-12-06T11:45:00Z", "en", now).label, "15m");
  assert.equal(compactSessionTime("2026-12-05T11:00:00Z", "en", now).label, "1d", "uses compact 1d instead of wide 'yesterday'");
  assert.notEqual(
    compactSessionTime("2026-11-01T12:00:00Z", "en", now).label,
    compactSessionTime("2026-12-06T11:59:00Z", "en", now).label,
    "1 month must never collide with 1 minute",
  );
  assert.notEqual(compactSessionTime("2026-12-05T11:00:00Z", "fr", now).label, "1d", "respects non-English locale");
});
