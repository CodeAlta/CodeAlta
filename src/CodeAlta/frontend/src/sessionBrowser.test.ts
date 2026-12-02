import test from "node:test";
import assert from "node:assert/strict";
import type { WorkspaceSnapshot } from "#neoastra";
import { allProjects, browseSessions, browserActivation, browserOmitted, browserScopeHas, browserWants, browseTree } from "./sessionBrowser";

const snapshot: WorkspaceSnapshot = { configured: true, projectsTruncated: false, sessionsTruncated: false, displayTextTruncated: false,
  projects: [{ id: "p", name: "Project", path: "/p", archived: false }], sessions: ["one", "two", "global"].map(id => ({ id,
    messageCount: null, automationId: null, worktreePath: null, worktreeRoot: null, worktreeName: null, worktreeMissing: false, forkedFromSessionId: null, forkedFromTitle: null, forkKind: null, forkTurnCount: 0, rewindCount: 0, archived: false, archivedAt: null, spaceId: null, title: id, fullTitle: `Saved ${id}`, fullTitleTruncated: false, createdAt: null, updatedAt: "saved-time",
    parentSessionId: null, lineageIssue: null, providerKey: null, scopeKind: id === "global" ? "global" : "project",
    projectId: id === "global" ? null : "p", workspacePath: id === "global" ? null : "/p" })) };
const tab = { sessionId: "one", projectId: "p", path: "/p" };

test("saved browsing filters title/ID in scope without selection and reports bounded omissions", () => {
  assert.equal(browseSessions(snapshot, "p", "SAVED ONE").rows[0].row.id, "one");
  assert.equal(browseSessions(snapshot, null, "global").rows.length, 1);
  assert.equal(browseSessions(snapshot, "p", "global").rows.length, 0);
  const many = { ...snapshot, sessionsTruncated: true, sessions: Array.from({ length: 205 }, (_, i) => ({ ...snapshot.sessions[0], id: `s${i}` })) };
  assert.deepEqual([browseSessions(many, "p", "").rows.length, browseSessions(many, "p", "").hidden, browseSessions(many, "p", "").incomplete], [200, 5, true]);
});

test("the tree of a search finds a match beyond the first 200 sessions, and counts the matches it shows", () => {
  const byId = (x: { id: string }, y: { id: string }) => x.id.localeCompare(y.id, undefined, { numeric: true });
  const many = { ...snapshot, sessions: [...Array.from({ length: 250 }, (_, i) => ({ ...snapshot.sessions[0], id: `s${i}`, fullTitle: `Saved s${i}` })),
    { ...snapshot.sessions[0], id: "kid", fullTitle: "The kid", parentSessionId: "s230" }] };
  const found = browseTree(many, "p", "the kid", byId);
  assert.deepEqual(found.rows.map(item => [item.row.id, item.depth, item.match]), [["s230", 0, false], ["kid", 1, true]]);
  assert.deepEqual([found.matched, found.shownMatches, found.hidden], [1, 1, 0]);
  const all = browseTree(many, "p", "", byId);
  assert.deepEqual([all.rows.length, all.matched, all.shownMatches, all.hidden], [200, 251, 200, 51]);
  assert.equal(all.rows.find(item => item.row.id === "kid"), undefined, "s230 and its child are past the first 200 rows");
  assert.equal(browseTree(many, null, "global", byId).rows.length, 0);
});

test("every project shows the sessions of each project and the chats as one tree, each opened in its own scope", () => {
  const byId = (x: { id: string }, y: { id: string }) => x.id.localeCompare(y.id);
  const row = snapshot.sessions[0];
  const space: WorkspaceSnapshot = { ...snapshot,
    projects: [...snapshot.projects, { id: "q", name: "Other", path: "/q", archived: false }, { id: "old", name: "Old", path: "/old", archived: true }],
    sessions: [...snapshot.sessions,
      // A child in another project, under a session of p.
      { ...row, id: "child", parentSessionId: "one", projectId: "q", workspacePath: "/q" },
      { ...row, id: "kept", projectId: "old", workspacePath: "/old" },
      // A session of a project the space does not show, and one that records no scope: neither is in a scope of the browser.
      { ...row, id: "elsewhere", projectId: "gone", workspacePath: "/gone" },
      { ...row, id: "unknown", scopeKind: null, projectId: null }] };
  const all = browseTree(space, allProjects, "", byId);
  assert.deepEqual(all.rows.map(item => [item.row.id, item.depth]), [["global", 0], ["kept", 0], ["one", 0], ["child", 1], ["two", 0]]);
  // Each row opens in the scope of its session, and is read-only in an archived project.
  assert.deepEqual(all.rows.map(item => [item.tab.projectId, item.valid, item.readOnly]), [[null, true, false], ["old", true, true], ["p", true, false], ["q", true, false], ["p", true, false]]);
  assert.deepEqual(all.rows.find(item => item.row.id === "child")!.tab, { sessionId: "child", projectId: "q", path: "/q" });
  // A search finds a session in every project, with its whole tree across projects, including label: filters.
  assert.deepEqual(browseTree(space, allProjects, "CHILD", byId).rows.map(item => [item.row.id, item.match]), [["one", false], ["child", true]]);
  const labelled: WorkspaceSnapshot = { ...space, sessions: space.sessions.map(item => item.id === "child" ? { ...item, labels: ["audit/weekly"] }
    : item.id === "two" ? { ...item, machineId: "remote-box" } : item) };
  assert.deepEqual(browseTree(labelled, allProjects, "label:audit", byId).rows.map(item => [item.row.id, item.match]), [["one", false], ["child", true]]);
  assert.equal(browseTree(labelled, allProjects, "", byId).rows.find(item => item.row.id === "two")!.remote, true);
  assert.equal(browseTree(labelled, allProjects, "", byId).rows.find(item => item.row.id === "one")!.remote, false);
  assert.deepEqual([browseSessions(space, allProjects, "").matched, browseSessions(space, "p", "").matched, browseSessions(space, null, "").matched], [5, 2, 1]);
  // In one project, the child in another project is not shown, and the project's archive makes every row read-only.
  assert.deepEqual(browseTree(space, "p", "", byId).rows.map(item => [item.row.id, item.depth]), [["one", 0], ["two", 0]]);
  assert.deepEqual(browseTree(space, "old", "", byId).rows.map(item => item.readOnly), [true]);
  assert.equal(browserScopeHas(space, allProjects)(space.sessions.find(item => item.id === "elsewhere")!), false);
});

test("every project counts the rows each project and the chats leave out, and asks for them as one list and one search", () => {
  const counted: WorkspaceSnapshot = { ...snapshot, omittedChatSessions: 3,
    projects: [{ ...snapshot.projects[0], omittedSessions: 5 }, { id: "q", name: "Other", path: "/q", archived: false, omittedSessions: 7 }, { id: "r", name: "Done", path: "/r", archived: false }] };
  assert.deepEqual([browserOmitted(counted, allProjects), browserOmitted(counted, "p"), browserOmitted(counted, "r"), browserOmitted(counted, null)], [15, 5, 0, 3]);
  assert.deepEqual(browserWants(allProjects, "release", 400), { list: { projectId: null, count: 400, all: true }, search: { text: "release", scoped: false, projectId: null, all: true } });
  assert.deepEqual(browserWants("p", "release", 200), { list: { projectId: "p", count: 200 }, search: { text: "release", scoped: true, projectId: "p" } });
  assert.deepEqual(browserWants(null, "", 200), { list: { projectId: null, count: 200 }, search: null });
});

test("activation requires current exact unique identity and revision; archives remain browsable", () => {
  assert.equal(browserActivation(snapshot, tab, 1, 1), true);
  assert.equal(browserActivation(snapshot, tab, 1, 3), false);
  assert.equal(browserActivation(undefined, tab, 1, 1), false);
  for (const changed of [{ ...snapshot, sessions: [] }, { ...snapshot, sessions: [...snapshot.sessions, snapshot.sessions[0]] },
    { ...snapshot, projects: [...snapshot.projects, snapshot.projects[0]] }, { ...snapshot, projects: [{ ...snapshot.projects[0], path: "/moved" }] },
    { ...snapshot, sessions: [{ ...snapshot.sessions[0], workspacePath: "/moved" }] }])
    assert.equal(browserActivation(changed, tab, 1, 1), false);
  assert.equal(browserActivation({ ...snapshot, projects: [{ ...snapshot.projects[0], archived: true }] }, tab, 1, 1), true);
});
