import assert from "node:assert/strict";
import test from "node:test";
import type { WorkspaceSnapshot } from "#neoastra";
import { archivedSessions, loadWorkspace, omittedSessions, sessionListChange, sessionListSignature, sessionListStructureSignature, sessionsForProject, unreadableProjectsNotice, withoutArchived, workspaceNotice, type WorkspaceState } from "./workspace";

const empty: WorkspaceSnapshot = {
  configured: true, projects: [], sessions: [], projectsTruncated: false,
  sessionsTruncated: false, displayTextTruncated: false,
};
const signal = { aborted: false } as AbortSignal;

test("workspace loading transitions to populated snapshot", async () => {
  const states: WorkspaceState[] = [];
  const snapshot: WorkspaceSnapshot = { ...empty, projects: [{ id: "p", name: "Project", path: "/p", archived: false }] };
  await loadWorkspace(async (request, options) => {
    assert.deepEqual(request, {});
    assert.equal(options.signal, signal);
    return snapshot;
  }, signal, state => states.push(state));
  assert.deepEqual(states, [{ kind: "loading" }, { kind: "ready", snapshot }]);
});

test("workspace distinguishes unconfigured from empty", async () => {
  const states: WorkspaceState[] = [];
  await loadWorkspace(async () => ({ ...empty, configured: false }), signal, state => states.push(state));
  assert.deepEqual(states.at(-1), { kind: "unconfigured" });
  await loadWorkspace(async () => empty, signal, state => states.push(state));
  assert.deepEqual(states.at(-1), { kind: "ready", snapshot: empty });
});

test("workspace reports read failure without exposing exception details", async () => {
  const states: WorkspaceState[] = [];
  await loadWorkspace(async () => { throw new Error("private path / credentials / locked cache"); }, signal, state => states.push(state));
  const state = states.at(-1);
  assert.equal(state?.kind, "error");
  if (state?.kind === "error") {
    assert.match(state.message, /close.*relaunch/i);
    assert.doesNotMatch(state.message, /private|credentials/);
  }
});

test("workspace ignores completion after abort", async () => {
  const states: WorkspaceState[] = [];
  let aborted = false;
  const controlled = { get aborted() { return aborted; } } as AbortSignal;
  const original = loadWorkspace(async () => empty, controlled, state => states.push(state));
  aborted = true;
  await original;
  assert.deepEqual(states, [{ kind: "loading" }]);
  await loadWorkspace(async () => { assert.fail("must not start after abort"); }, controlled, state => states.push(state));
  assert.equal(states.length, 1);
});

test("workspace ignores failure after abort", async () => {
  const states: WorkspaceState[] = [];
  let aborted = false;
  const controlled = { get aborted() { return aborted; } } as AbortSignal;
  const original = loadWorkspace(async () => { throw new Error("late failure"); }, controlled, state => states.push(state));
  aborted = true;
  await original;
  assert.deepEqual(states, [{ kind: "loading" }]);
});

test("workspace keeps persisted global/project scope and unverified or truncated unmatched sessions visible", () => {
  const session = { messageCount: null, automationId: null, worktreePath: null, worktreeRoot: null, worktreeName: null, worktreeMissing: false, forkedFromSessionId: null, forkedFromTitle: null, forkKind: null, forkTurnCount: 0, rewindCount: 0, archived: false, archivedAt: null, spaceId: null, createdAt: null, id: "s", title: "Saved title", fullTitle: "Saved title", fullTitleTruncated: false, parentSessionId: null,
    scopeKind: "project", projectId: "p", lineageIssue: null, workspacePath: "/p", providerKey: null, updatedAt: "2026-01-01T00:00:00Z" };
  const snapshot: WorkspaceSnapshot = {
    ...empty, projects: [{ id: "p", name: "Project", path: "/p", archived: false }],
    sessions: [session, { ...session, id: "global", scopeKind: "global", projectId: null },
      { ...session, id: "global-in-project", scopeKind: "global", projectId: null },
      { ...session, id: "unmatched", scopeKind: null, projectId: null, workspacePath: "/other" },
      { ...session, id: "unverified", scopeKind: null, projectId: null },
      { ...session, id: "omitted", projectId: "omitted", workspacePath: "/omitted" }],
  };
  assert.deepEqual(sessionsForProject(snapshot, "p").map(value => value.id), ["s", "unverified"]);
  assert.deepEqual(sessionsForProject(snapshot, null).map(value => value.id), ["global", "global-in-project", "unmatched", "omitted"]);
});

test("workspace says what the display limits leave out, and that older sessions are still reached", () => {
  assert.equal(workspaceNotice(empty), null);
  assert.match(workspaceNotice({ ...empty, projectsTruncated: true })!, /up to 1000 projects/i);
  assert.match(workspaceNotice({ ...empty, sessionsTruncated: true })!, /older sessions are listed when a list is extended or a search finds them/i);
  assert.match(workspaceNotice({ ...empty, displayTextTruncated: true })!, /shortened/i);
});

test("a list that leaves more or fewer older sessions out is another list: Show more counts them", () => {
  const busy = (omittedSessions: number): WorkspaceSnapshot => ({ ...empty, sessionsTruncated: true, projects: [{ id: "busy", name: "Busy", path: "/busy", archived: false, omittedSessions }] });
  assert.equal(sessionListSignature(busy(7)), sessionListSignature(busy(7)));
  assert.notEqual(sessionListSignature(busy(7)), sessionListSignature(busy(8)));
  assert.notEqual(sessionListSignature({ ...busy(7), omittedChatSessions: 2 }), sessionListSignature(busy(7)));
  assert.notEqual(sessionListSignature({ ...busy(7), wantedTruncated: true }), sessionListSignature(busy(7)));
});

test("a session that gets or loses a label makes another list: the Explorer shows its labels", () => {
  const session: WorkspaceSnapshot["sessions"][number] = { id: "s1", title: "Audit", fullTitle: "Audit", fullTitleTruncated: false, parentSessionId: null, scopeKind: "project",
    projectId: "p1", lineageIssue: null, createdAt: null, workspacePath: "/p1", providerKey: "fixture", updatedAt: "2026-11-01T00:00:00Z", messageCount: null, automationId: null,
    worktreePath: null, worktreeRoot: null, worktreeName: null, worktreeMissing: false, forkedFromSessionId: null, forkedFromTitle: null, forkKind: null, forkTurnCount: 0,
    rewindCount: 0, spaceId: null, archived: false, archivedAt: null };
  const listed = (labels?: string[]): WorkspaceSnapshot => ({ ...empty, sessions: [{ ...session, ...labels ? { labels } : {} }] });
  assert.equal(sessionListSignature(listed()), sessionListSignature(listed([])));
  assert.notEqual(sessionListSignature(listed()), sessionListSignature(listed(["audit"])));
  assert.notEqual(sessionListSignature(listed(["audit"])), sessionListSignature(listed(["audit", "bug"])));
  assert.notEqual(sessionListSignature({ ...empty, sessions: [{ ...session, modelId: "opus" }] }), sessionListSignature({ ...empty, sessions: [{ ...session, modelId: "sonnet" }] }));
  assert.notEqual(sessionListSignature({ ...empty, sessions: [{ ...session, reasoningEffort: "high" }] }), sessionListSignature({ ...empty, sessions: [{ ...session, reasoningEffort: "low" }] }));
  assert.notEqual(sessionListSignature({ ...empty, sessions: [{ ...session, remoteState: "working" }] }), sessionListSignature({ ...empty, sessions: [{ ...session, remoteState: "waiting" }] }));
  assert.notEqual(sessionListSignature({ ...empty, sessions: [{ ...session, remoteQueuedPosition: 2 }] }), sessionListSignature({ ...empty, sessions: [{ ...session, remoteQueuedPosition: 1 }] }));
});

test("a list says how many of its older sessions the window was not given, and nothing when it has them all", () => {
  const snapshot: WorkspaceSnapshot = { ...empty, sessionsTruncated: true, omittedChatSessions: 3,
    projects: [{ id: "busy", name: "Busy", path: "/busy", archived: false, omittedSessions: 211 }, { id: "quiet", name: "Quiet", path: "/quiet", archived: false }] };
  assert.equal(omittedSessions(snapshot, "busy"), 211);
  assert.equal(omittedSessions(snapshot, "quiet"), 0);
  assert.equal(omittedSessions(snapshot, "unknown"), 0);
  assert.equal(omittedSessions(snapshot, null), 3);
  assert.equal(omittedSessions(empty, null), 0);
});

test("workspace names the project files it could not read", () => {
  assert.equal(unreadableProjectsNotice(empty, "en"), null);
  assert.equal(unreadableProjectsNotice({ ...empty, unreadableProjectFiles: [] }, "en"), null);
  assert.equal(unreadableProjectsNotice({ ...empty, unreadableProjectFiles: ["C:\\alta\\projects\\broken.md"] }, "en"),
    "The project file C:\\alta\\projects\\broken.md cannot be read, so its project is not listed.");
  const two = unreadableProjectsNotice({ ...empty, unreadableProjectFiles: ["/a.md", "/b.md"] }, "fr")!;
  assert.match(two, /\/a\.md, \/b\.md/);
  assert.doesNotMatch(two, /cannot be read/, "the notice is translated");
});

test("session list signature tracks activity timestamps while structure signature ignores updatedAt-only refreshes", () => {
  const session = { id: "a", title: "A", parentSessionId: null, scopeKind: "project", projectId: "p", workspacePath: "/p", updatedAt: "2026-01-01T00:00:00Z" };
  const snapshot = (...sessions: object[]) => ({ ...empty, sessions }) as unknown as WorkspaceSnapshot;
  const shown = sessionListSignature(snapshot(session));
  const shownStructure = sessionListStructureSignature(snapshot(session));

  const updated = snapshot({ ...session, updatedAt: "2026-01-02T00:00:00Z" });
  assert.notEqual(sessionListSignature(updated), shown, "updatedAt changes must refresh Explorer timestamps and recency order");
  assert.equal(sessionListStructureSignature(updated), shownStructure, "updatedAt-only refresh is not a structural change");
  assert.equal(sessionListChange(snapshot(session), snapshot(session)), null);
  assert.equal(sessionListChange(snapshot(session), updated), "activity");
  assert.equal(sessionListChange(snapshot(session), updated, true), "structure", "archive membership changed too");
  for (const change of [{ machineId: "other" }, { spaceId: "work" }, { providerKey: "other" }, { createdAt: session.updatedAt }]) {
    const moved = snapshot({ ...session, ...change, updatedAt: "2026-01-03T00:00:00Z" });
    assert.notEqual(sessionListStructureSignature(moved), shownStructure, "identity or provider change must invalidate stale captures");
    assert.equal(sessionListChange(snapshot(session), moved), "structure");
  }
  assert.notEqual(sessionListSignature(snapshot(session, { ...session, id: "b", parentSessionId: "a" })), shown, "a sub-session appeared");
  assert.notEqual(sessionListStructureSignature(snapshot(session, { ...session, id: "b", parentSessionId: "a" })), shownStructure, "a sub-session is a structural change");
  assert.notEqual(sessionListSignature(snapshot({ ...session, title: "Renamed" })), shown);
  // A rewind made through the alta tool changes nothing else of the row: the list is still read again, and the pane of the session with it.
  assert.notEqual(sessionListSignature(snapshot({ ...session, rewindCount: 1 })), sessionListSignature(snapshot({ ...session, rewindCount: 0, spaceId: null })), "the session was rewound");
  assert.notEqual(sessionListSignature(snapshot({ ...session, forkedFromSessionId: "source", forkKind: "fork" })), sessionListSignature(snapshot({ ...session, forkedFromSessionId: null, forkKind: null })));
  assert.equal(sessionListSignature(snapshot({ ...session, id: "b" }, session)), sessionListSignature(snapshot(session, { ...session, id: "b" })));
  assert.notEqual(sessionListSignature(snapshot({ ...session, archived: true })), sessionListSignature(snapshot({ ...session, archived: false })), "the session was archived");
});

test("the window lists the sessions that are not archived, and finds the archived ones apart, the one archived last first", () => {
  const session = { id: "a", title: "A", archived: false, archivedAt: null, updatedAt: "2026-01-01T00:00:00Z" };
  const snapshot = (...sessions: object[]) => ({ ...empty, sessions }) as unknown as WorkspaceSnapshot;
  const plain = snapshot(session, { ...session, id: "b" });
  assert.equal(withoutArchived(plain), plain, "Nothing archived: the same snapshot.");
  const mixed = snapshot(session, { ...session, id: "old", archived: true, archivedAt: "2026-02-01T00:00:00Z" },
    { ...session, id: "new", archived: true, archivedAt: "2026-03-01T00:00:00Z" }, { ...session, id: "untimed", archived: true, updatedAt: "2026-01-15T00:00:00Z" });
  assert.deepEqual(withoutArchived(mixed).sessions.map(value => value.id), ["a"]);
  assert.deepEqual(archivedSessions(mixed).map(value => value.id), ["new", "old", "untimed"]);
  assert.equal(mixed.sessions.length, 4, "The snapshot itself is left as it is.");
});
