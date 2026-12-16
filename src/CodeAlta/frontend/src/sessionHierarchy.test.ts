import assert from "node:assert/strict";
import test from "node:test";
import type { WorkspaceSession } from "#neoastra";
import { buildSessionHierarchy, sessionHierarchy } from "./sessionHierarchy";

const date = (day: number) => `2026-01-${String(day).padStart(2, "0")}T00:00:00Z`;
const row = (id: string, parentSessionId: string | null = null, day = 1, title = id): WorkspaceSession => ({
  messageCount: null, automationId: null, worktreePath: null, worktreeRoot: null, worktreeName: null, worktreeMissing: false, forkedFromSessionId: null, forkedFromTitle: null, forkKind: null, forkTurnCount: 0, rewindCount: 0, archived: false, archivedAt: null, spaceId: null, createdAt: null, id, title, fullTitle: title, fullTitleTruncated: false, parentSessionId, scopeKind: "project", projectId: "p1",
  workspacePath: "/p1", lineageIssue: null, providerKey: "fixture", updatedAt: date(day),
});

test("shown side forks nest only while linked and are not sub-agents", () => {
  const source = row("source");
  const shown = { ...row("side"), forkKind: "side", forkedFromSessionId: source.id };
  const sessions = [source, shown, { ...shown, id: "independent", forkKind: "fork" }];
  const rows = sessionHierarchy(sessions, sessions, "p1");
  assert.equal(rows.find(item => item.session.id === "side")?.depth, 1);
  assert.equal(rows.find(item => item.session.id === "independent")?.depth, 0);
  assert.equal(shown.parentSessionId, null);
});

test("out-of-order nested rows retain all descendants and sort roots by latest descendant", () => {
  const sessions = [row("grandchild", "child", 7), row("older-root", null, 5), row("child", "parent", 2), row("parent", null, 1)];
  const rows = sessionHierarchy(sessions, sessions, "p1");
  assert.deepEqual(rows.map(item => [item.session.id, item.depth]), [
    ["parent", 0], ["child", 1], ["grandchild", 2], ["older-root", 0],
  ]);
  assert.match(rows[1].tooltip, /Child of 'parent'/);
});

test("a child of an archived session is at the top of its list, as a child of that session, without a warning", () => {
  const parent = { ...row("parent", null, 1, "Plan"), archived: true, archivedAt: date(3) };
  const child = row("child", "parent", 2);
  const rows = sessionHierarchy([child], [child, parent], "p1");
  assert.deepEqual(rows.map(item => [item.session.id, item.depth, item.diagnostic, item.parentElsewhere?.id]), [["child", 0, null, "parent"]]);
  assert.match(rows[0].tooltip, /Child of 'Plan', archived/);
});

test("missing, wrong project/path, unverified, self and cyclic parent remain visible as root diagnostics", () => {
  const sessions = [row("missing", "absent"), row("cross", "other"), row("unverified", "no-header"),
    row("self", "self"), row("cycle-a", "cycle-b"), row("cycle-b", "cycle-a"),
    row("wrong-path", "same-path"), row("invalid", null), row("other", null), row("no-header", null), row("same-path", null)];
  sessions[7] = { ...sessions[7], lineageIssue: "invalid_parent" };
  sessions[8] = { ...sessions[8], projectId: "p2" };
  sessions[9] = { ...sessions[9], scopeKind: null };
  sessions[10] = { ...sessions[10], workspacePath: "/other" };
  const rows = sessionHierarchy(sessions, sessions, "p1");
  assert.equal(rows.length, sessions.length);
  assert.deepEqual(new Set(rows.map(item => item.session.id)), new Set(sessions.map(item => item.id)));
  for (const id of ["missing", "unverified", "self", "cycle-a", "cycle-b", "wrong-path", "invalid"]) {
    const actual = rows.find(item => item.session.id === id)!;
    assert.equal(actual.depth, 0);
    assert.match(actual.tooltip, /root/i);
  }
  // A child of a session listed elsewhere is at the top of its list, and nothing is wrong with it: it names its parent.
  const cross = rows.find(item => item.session.id === "cross")!;
  assert.deepEqual([cross.depth, cross.diagnostic, cross.parentElsewhere?.id], [0, null, "other"]);
  assert.match(cross.tooltip, /Child of 'other', listed elsewhere/);
  assert.match(rows.find(item => item.session.id === "self")!.diagnostic!, /cycle/);
  // A header from a different project is not authority even if the on-screen rail path coincides.
  const samePathWrongRef = sessionHierarchy([row("child", "parent"), { ...row("parent"), projectId: "p2" }],
    [row("child", "parent"), { ...row("parent"), projectId: "p2" }], "p1");
  assert.equal(samePathWrongRef.find(item => item.session.id === "child")!.depth, 0);
});

test("a child says whose it is, and long titles keep bounded tooltip provenance", () => {
  const title = "Long title ".repeat(40);
  const sessions = [row("parent"), row("child", "parent", 2, title), row("unrelated")];
  sessions[1] = { ...sessions[1], title: title.slice(0, 256) };
  const rows = sessionHierarchy(sessions, sessions, "p1").filter(item => item.session.id === "child");
  assert.deepEqual(rows.map(item => [item.session.id, item.depth]), [["child", 1]]);
  assert.match(rows[0].tooltip, /Child of 'parent'/);
  assert.ok(rows[0].tooltip.includes(title));
  const truncated = sessionHierarchy([{ ...row("limit"), fullTitleTruncated: true }], [], null);
  assert.match(truncated[0].tooltip, /title truncated/);
  assert.deepEqual(sessionHierarchy(sessions, sessions.slice(0, 1), "p1").map(item => item.session.id).sort(),
    ["child", "parent", "unrelated"]);
});

test("bounded 500-row cycles and missing parents terminate without duplication", () => {
  const sessions = Array.from({ length: 500 }, (_, index) => row(`s${index}`, index === 0 ? "s499" : `s${index - 1}`));
  const rows = sessionHierarchy(sessions, sessions, "p1");
  assert.equal(rows.length, 500);
  assert.ok(rows.every(item => item.depth === 0 && item.diagnostic?.includes("cycle")));
  const incomplete = sessionHierarchy(sessions.slice(1), sessions.slice(1), "p1");
  assert.equal(incomplete.length, 499);
});

test("a row says how many sessions it started, and a session of another scope is not counted", () => {
  const sessions = [row("parent"), row("first", "parent", 2), row("second", "parent", 3), row("nested", "first", 4), row("alone")];
  const counts = Object.fromEntries(sessionHierarchy(sessions, sessions, "p1").map(item => [item.session.id, item.subAgents]));
  assert.deepEqual(counts, { parent: 2, second: 0, first: 1, nested: 0, alone: 0 });
  // A child of another scope is not a sub-agent of the row: it is one of its children listed elsewhere.
  const away = { ...row("away", "parent", 5), projectId: "p2", workspacePath: "/p2" };
  const parent = sessionHierarchy(sessions, [...sessions, away], "p1").find(item => item.session.id === "parent")!;
  assert.deepEqual([parent.subAgents, parent.childrenElsewhere?.map(item => item.id)], [2, ["away"]]);
  // A child whose parent is not shown is a root: its parent is not there to count it.
  assert.deepEqual(sessionHierarchy([sessions[1]], sessions, "p1").map(item => [item.session.id, item.depth, item.subAgents]), [["first", 0, 0]]);
});

test("buildSessionHierarchy holds displayed root and child order when given calm held ranks and reports latestIds", () => {
  const initial = [row("top", null, 5), row("old", null, 2), row("c-new", "old", 3), row("c-old", "old", 1)];
  const first = buildSessionHierarchy(initial, initial, "p1");
  assert.deepEqual(first.shownIds, ["top", "old", "c-new", "c-old"]);
  assert.deepEqual(first.latestIds, ["top", "old", "c-new", "c-old"]);

  // Updating `old` and `c-old` makes them newest, but held ranks keep the displayed order until calm order settles.
  const held = new Map(first.shownIds.map((id, index) => [id, index]));
  const updated = [row("top", null, 5), row("old", null, 9), row("c-new", "old", 3), row("c-old", "old", 8)];
  const next = buildSessionHierarchy(updated, updated, "p1", held);
  assert.deepEqual(next.shownIds, ["top", "old", "c-new", "c-old"], "held order stays steady for roots and children");
  assert.deepEqual(next.latestIds, ["old", "c-old", "c-new", "top"], "latestIds captures the pending reorder");

  // Once settled (held = null), the new recency order takes effect.
  const settled = buildSessionHierarchy(updated, updated, "p1", null);
  assert.deepEqual(settled.shownIds, ["old", "c-old", "c-new", "top"]);
});
