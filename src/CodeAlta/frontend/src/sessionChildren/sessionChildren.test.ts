import assert from "node:assert/strict";
import test from "node:test";
import type { WorkspaceDeleteSessionTreeRequest, WorkspaceDeleteSessionTreeResponse, WorkspaceSession, WorkspaceSessionChildrenResponse } from "#neoastra";
import { translate } from "../localization";
import type { RemoteSessionDeletion } from "../machines/remoteSessionDeletion";
import { deleteSessionTree, localDescendantCount, readSessionChildren, remoteChildren, sessionsAtWork, sessionTreeFailureMessages, sessionTreeMessage, treeDeletable, treeSessions, type SessionChildren } from "./sessionChildren";

const epoch = "12345678-1234-1234-1234-123456789abc";
// No session of another machine is below the trees of most tests: a call would be a failure of the test.
const noRemote = async (): Promise<RemoteSessionDeletion> => { throw new Error("unexpected"); };
const fixtureSession = (id: string, changes: Partial<WorkspaceSession> = {}): WorkspaceSession => ({
  id, title: id, fullTitle: id, fullTitleTruncated: false, workspacePath: "/chats", providerKey: "codex", updatedAt: "2026-10-14T10:00:00Z",
  createdAt: "2026-10-14T09:00:00Z", parentSessionId: null, scopeKind: "global", projectId: null, lineageIssue: null, messageCount: 2,
  automationId: null, worktreePath: null, worktreeRoot: null, worktreeName: null, worktreeMissing: false, forkedFromSessionId: null,
  forkedFromTitle: null, forkKind: null, forkTurnCount: 0, rewindCount: 0, archived: false, archivedAt: null, spaceId: null, ...changes,
});

// A chat with a session in a project, which has a chat of its own, and a second chat.
const reply = (changes: Partial<WorkspaceSessionChildrenResponse> = {}): WorkspaceSessionChildrenResponse => ({
  status: "ok", hostEpoch: epoch, sessionId: "parent", root: fixtureSession("parent", { spaceId: "work" }), rootAtWork: false,
  children: [
    { session: fixtureSession("child", { scopeKind: "project", projectId: "p1", workspacePath: "/p1" }), parentSessionId: "parent", depth: 1, atWork: false },
    { session: fixtureSession("grandchild"), parentSessionId: "child", depth: 2, atWork: false },
    { session: fixtureSession("second"), parentSessionId: "parent", depth: 1, atWork: false },
  ],
  descendantIds: ["child", "grandchild", "second"], directCount: 2, totalCount: 3, activeChildCount: 0, truncated: false, ...changes,
});

test("the child sessions are read from the host, which answers about the session asked", async () => {
  let answer = reply();
  const requests: unknown[] = [];
  const invoke = async (request: unknown) => { requests.push(request); return answer; };
  const read = await readSessionChildren(invoke, epoch, "parent");
  assert.equal(read.kind, "read");
  if (read.kind !== "read") return;
  assert.deepEqual([read.value.direct, read.value.total, read.value.children.map(child => `${child.session.id}@${child.depth}<${child.parentSessionId}`)],
    [2, 3, ["child@1<parent", "grandchild@2<child", "second@1<parent"]]);
  assert.deepEqual(requests, [{ expectedHostEpoch: epoch, sessionId: "parent" }]);

  answer = reply({ sessionId: "other" });
  assert.deepEqual(await readSessionChildren(invoke, epoch, "parent"), { kind: "error", code: "read_failed" });
  answer = reply({ status: "session_missing", root: null });
  assert.deepEqual(await readSessionChildren(invoke, epoch, "parent"), { kind: "error", code: "session_missing" });
  assert.deepEqual(await readSessionChildren(async () => { throw new Error("gone"); }, epoch, "parent"), { kind: "error", code: "read_failed" });
  assert.deepEqual(await readSessionChildren(invoke, null, "parent"), { kind: "error", code: "unconfigured" });
});

test("a tree is deleted in one go only when the host listed it all and nothing in it is at work", async () => {
  const read = await readSessionChildren(async () => reply(), epoch, "parent");
  assert.equal(read.kind, "read");
  if (read.kind !== "read") return;
  const tree: SessionChildren = read.value;
  assert.equal(treeDeletable(tree), true);
  const working: SessionChildren = { ...tree, children: tree.children.map(child => child.session.id === "grandchild" ? { ...child, atWork: true } : child) };
  assert.deepEqual(sessionsAtWork(working).map(session => session.id), ["grandchild"]);
  assert.equal(treeDeletable(working), false);
  assert.deepEqual(sessionsAtWork({ ...tree, rootAtWork: true }).map(session => session.id), ["parent"]);
  assert.equal(treeDeletable({ ...tree, rootAtWork: true }), false);
  const truncated = await readSessionChildren(async () => reply({ truncated: true, activeChildCount: 2 }), epoch, "parent");
  assert.equal(truncated.kind, "read");
  assert.equal(truncated.value.activeChildCount, 2, "Count sessions at work even below the displayed rows.");
  assert.equal(treeDeletable(truncated.value), false);
  // More descendants than the host gives the identities of: never a partial confirmation.
  assert.equal(treeDeletable({ ...tree, descendantIds: [] }), false);
  assert.equal(treeDeletable({ ...tree, children: [], descendantIds: [], direct: 0, total: 0 }), false);
});

test("children on other machines are counted and shown, and deleted with the tree", async () => {
  const remote = { session: fixtureSession("remote", { machineId: "mac" }), parentSessionId: "parent", depth: 1, atWork: false };
  // The host counts the remote child in the totals and gives no identity for it: its machine deletes it.
  const mixed = await readSessionChildren(async () => reply({ children: [...reply().children, remote], directCount: 3, totalCount: 4 }), epoch, "parent");
  if (mixed.kind !== "read") throw new Error("unread");
  assert.equal(mixed.value.total, 4);
  assert.equal(localDescendantCount(mixed.value), 3);
  assert.deepEqual(remoteChildren(mixed.value).map(child => child.session.id), ["remote"]);
  assert.equal(treeDeletable(mixed.value), true);

  // Only remote children: the tree is theirs to delete, and the host has nothing else to confirm.
  const only = await readSessionChildren(async () => reply({ children: [remote], descendantIds: [], directCount: 1, totalCount: 1 }), epoch, "parent");
  if (only.kind !== "read") throw new Error("unread");
  assert.equal(localDescendantCount(only.value), 0);
  assert.equal(treeDeletable(only.value), true);
  assert.equal(treeDeletable({ ...only.value, total: 0, children: [] }), false);

  // A run is never cut, wherever it is: a remote child at work still makes the deletion wait.
  assert.equal(treeDeletable({ ...mixed.value, children: mixed.value.children.map(child => child.session.id === "remote" ? { ...child, atWork: true } : child) }), false);
});

test("the deletion confirms the title of the session and the descendants the user saw", async () => {
  const read = await readSessionChildren(async () => reply(), epoch, "parent");
  if (read.kind !== "read") throw new Error("unread");
  const requests: WorkspaceDeleteSessionTreeRequest[] = [];
  let answer: WorkspaceDeleteSessionTreeResponse = { status: "ok", hostEpoch: epoch, sessionId: "parent", deleted: ["grandchild", "child", "second", "parent"], blockingSessionId: null };
  const invoke = async (request: WorkspaceDeleteSessionTreeRequest) => { requests.push(request); return answer; };

  assert.deepEqual(await deleteSessionTree(invoke, epoch, { scope: "global", projectPath: "/chats" }, read.value, noRemote),
    { kind: "deleted", deleted: ["grandchild", "child", "second", "parent"], kept: [] });
  assert.deepEqual(requests[0], { expectedHostEpoch: epoch, scope: "global", projectId: null, projectPath: "/chats", sessionId: "parent",
    confirmedTitle: "parent", descendants: ["child", "grandchild", "second"] });
  await deleteSessionTree(invoke, epoch, { scope: "project", projectId: "p1", projectPath: "/p1" }, read.value, noRemote);
  assert.deepEqual([requests[1].scope, requests[1].projectId, requests[1].projectPath], ["project", "p1", "/p1"]);

  answer = { status: "session_in_use", hostEpoch: epoch, sessionId: "parent", deleted: [], blockingSessionId: "grandchild" };
  assert.deepEqual(await deleteSessionTree(invoke, epoch, { scope: "global", projectPath: "/chats" }, read.value, noRemote),
    { kind: "error", code: "session_in_use", deleted: [], blocking: "grandchild" });
  answer = { status: "delete_partial", hostEpoch: epoch, sessionId: "parent", deleted: ["grandchild"], blockingSessionId: "child" };
  assert.deepEqual(await deleteSessionTree(invoke, epoch, { scope: "global", projectPath: "/chats" }, read.value, noRemote),
    { kind: "error", code: "delete_partial", deleted: ["grandchild"], blocking: "child" });
  // An answer about another session confirms nothing; a failed call may have deleted something.
  answer = { status: "ok", hostEpoch: epoch, sessionId: "other", deleted: [], blockingSessionId: null };
  assert.equal((await deleteSessionTree(invoke, epoch, { scope: "global", projectPath: "/chats" }, read.value, noRemote)).kind, "error");
  assert.deepEqual(await deleteSessionTree(async () => { throw new Error("lost"); }, epoch, { scope: "global", projectPath: "/chats" }, read.value, noRemote),
    { kind: "error", code: "delete_unconfirmed", deleted: [], blocking: null });
});

test("the sessions of other machines are deleted by their machines first, and a refusal leaves the rest whole", async () => {
  const mac = (id: string) => ({ session: fixtureSession(id, { machineId: "mac" }), parentSessionId: "parent", depth: 1, atWork: false });
  const read = await readSessionChildren(async () => reply({ children: [...reply().children, mac("r1"), mac("r2")], directCount: 4, totalCount: 5 }), epoch, "parent");
  if (read.kind !== "read") throw new Error("unread");
  const calls: string[] = [];
  const invoke = async (request: WorkspaceDeleteSessionTreeRequest): Promise<WorkspaceDeleteSessionTreeResponse> => {
    calls.push(`local:${request.descendants.join(",")}`);
    return { status: "ok", hostEpoch: epoch, sessionId: "parent", deleted: ["grandchild", "child", "second", "parent"], blockingSessionId: null };
  };
  const target = { scope: "global", projectPath: "/chats" } as const;

  assert.deepEqual(await deleteSessionTree(invoke, epoch, target, read.value, async session => { calls.push(`remote:${session.id}`); return { kind: "deleted" }; }),
    { kind: "deleted", deleted: ["r1", "r2", "grandchild", "child", "second", "parent"], kept: [] });
  assert.deepEqual(calls, ["remote:r1", "remote:r2", "local:child,grandchild,second"]);

  // A machine that does not answer, or refuses: nothing of this computer is deleted, and the session is named.
  calls.length = 0;
  const refuse = (code: string) => async (session: WorkspaceSession): Promise<RemoteSessionDeletion> => session.id === "r2" ? { kind: "error", code, message: null } : { kind: "deleted" };
  assert.deepEqual(await deleteSessionTree(invoke, epoch, target, read.value, refuse("machine_offline")),
    { kind: "error", code: "machine_offline", deleted: ["r1"], blocking: "r2", remote: true });
  assert.deepEqual(calls, []);

  // A machine on a version without the call cannot delete: its session stays there, and the rest is deleted.
  assert.deepEqual(await deleteSessionTree(invoke, epoch, target, read.value, refuse("method_not_found")),
    { kind: "deleted", deleted: ["r1", "grandchild", "child", "second", "parent"], kept: ["r2"] });
  assert.deepEqual(calls, ["local:child,grandchild,second"]);

  // The deletion on this computer fails after the machines deleted theirs: what they deleted is told too.
  const failing = async (): Promise<WorkspaceDeleteSessionTreeResponse> => ({ status: "descendants_changed", hostEpoch: epoch, sessionId: "parent", deleted: [], blockingSessionId: null });
  const partial = await deleteSessionTree(failing, epoch, target, read.value, async () => ({ kind: "deleted" }));
  assert.deepEqual(partial,
    { kind: "error", code: "descendants_changed", deleted: ["r1", "r2"], blocking: null });
  if (partial.kind !== "error") throw new Error("expected a refusal after deleting remote children");
  assert.deepEqual(sessionTreeFailureMessages(partial), [sessionTreeMessage("delete_partial"), sessionTreeMessage("descendants_changed")]);
  assert.deepEqual(sessionTreeFailureMessages({ ...partial, code: "busy" }), [sessionTreeMessage("delete_partial")], "a busy local host does not undo remote deletions");
});

test("every refusal is told in the words of the window, in every language", () => {
  for (const code of ["descendants_changed", "session_in_use", "queue_pending", "invalid_lineage", "session_missing", "delete_partial", "busy", "stale_epoch", "closed", "read_failed", "delete_unconfirmed"]) {
    const key = sessionTreeMessage(code);
    assert.notEqual(translate("fr", key), key, code);
  }
  assert.match(sessionTreeMessage("descendants_changed"), /changed/);
  assert.match(sessionTreeMessage("queue_pending"), /queued prompts/);
  assert.match(sessionTreeMessage("invalid_lineage"), /parent links/);
});

test("the sessions a tree deletion deletes include the descendants the window does not show, as far as it knows them", () => {
  const shown = fixtureSession("child");
  const tree: SessionChildren = { root: fixtureSession("parent"), rootAtWork: false, children: [{ session: shown, parentSessionId: "parent", depth: 1, atWork: false }],
    descendantIds: ["child", "hidden", "unknown"], direct: 1, total: 3, activeChildCount: 0, truncated: true };
  const listed = [fixtureSession("parent"), fixtureSession("hidden"), fixtureSession("outside")];
  // "unknown" is in no list the window has: it cannot be named, and "outside" is not part of the tree.
  assert.deepEqual(treeSessions(tree, listed).map(session => session.id), ["parent", "child", "hidden"]);
});
