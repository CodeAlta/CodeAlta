import assert from "node:assert/strict";
import test from "node:test";
import type { MachineDeleteSessionRequest, WorkspaceSession, WorkspaceSnapshot } from "#neoastra";
import { translate } from "../localization";
import { deleteRemoteSession, remoteDeletionMessage, remoteDeletionRecovery } from "./remoteSessionDeletion";

const epoch = "11111111-1111-4111-8111-111111111111";
const row = (id: string, changes: Partial<WorkspaceSession> = {}): WorkspaceSession => ({
  id, title: id, fullTitle: id, fullTitleTruncated: false, workspacePath: "/p", providerKey: "codex", updatedAt: "2026-12-03T10:00:00Z",
  createdAt: "2026-12-03T09:00:00Z", parentSessionId: null, scopeKind: "project", projectId: "p1", lineageIssue: null, messageCount: 2,
  automationId: null, worktreePath: null, worktreeRoot: null, worktreeName: null, worktreeMissing: false, forkedFromSessionId: null,
  forkedFromTitle: null, forkKind: null, forkTurnCount: 0, rewindCount: 0, archived: false, archivedAt: null, spaceId: null, machineId: "mac", ...changes,
});
const snapshot = (sessions: WorkspaceSession[]): WorkspaceSnapshot => ({ configured: true, projects: [{ id: "p1", name: "P", path: "/p", archived: false }], sessions,
  projectsTruncated: false, sessionsTruncated: false, displayTextTruncated: false });

test("a session of a machine is deleted by that machine, named by its id and the title the user saw", async () => {
  const requests: MachineDeleteSessionRequest[] = [];
  const invoke = async (request: MachineDeleteSessionRequest) => { requests.push(request); return { status: "ok", message: null }; };
  assert.deepEqual(await deleteRemoteSession(invoke, epoch, row("s1", { title: "Pack launcher" }), "key-1"), { kind: "deleted" });
  assert.deepEqual(requests, [{ expectedEpoch: epoch, machineId: "mac", clientRequestId: "key-1", sessionId: "s1", confirmedTitle: "Pack launcher" }]);

  assert.deepEqual(await deleteRemoteSession(async () => ({ status: "run_active", message: null }), epoch, row("s1"), "k"), { kind: "error", code: "run_active", message: null });
  assert.deepEqual(await deleteRemoteSession(async () => ({ status: "forbidden", message: "no" }), epoch, row("s1"), "k"), { kind: "error", code: "forbidden", message: "no" });
  // A machine without the call ran nothing: the protocol's own words are left out.
  assert.deepEqual(await deleteRemoteSession(async () => ({ status: "method_not_found", message: "No handler for this method." }), epoch, row("s1"), "k"),
    { kind: "error", code: "method_not_found", message: null });
  // No answer is not a refusal: the session may be gone, and nothing is retried.
  assert.deepEqual(await deleteRemoteSession(async () => { throw new Error("lost"); }, epoch, row("s1"), "k"), { kind: "error", code: "delete_unconfirmed", message: null });
  assert.deepEqual(await deleteRemoteSession(invoke, null, row("s1"), "k"), { kind: "error", code: "unconfigured", message: null });
  assert.deepEqual(await deleteRemoteSession(invoke, epoch, row("s1", { machineId: null }), "k"), { kind: "error", code: "unconfigured", message: null });
  assert.equal(requests.length, 1);
});

test("every refusal of a machine is told in words, in every language", () => {
  for (const code of ["forbidden", "machine_offline", "unauthorized", "not_found", "node.stopping", "method_not_found", "run_active", "has_children", "session_missing", "busy", "delete_unconfirmed"]) {
    const key = remoteDeletionMessage(code);
    for (const locale of ["en", "es", "fr", "de", "ja", "zh-CN"] as const) assert.ok(translate(locale, key).length > 0, `${code} in ${locale}`);
  }
  assert.equal(remoteDeletionMessage("forbidden"), "This computer may not delete sessions on that machine.");
  assert.notEqual(translate("fr", remoteDeletionMessage("forbidden")), translate("en", remoteDeletionMessage("forbidden")));
});

test("once a session of a machine is gone from the list, the first one left in its project is shown", () => {
  const gone = row("s1");
  assert.deepEqual(remoteDeletionRecovery(snapshot([row("s2")]), gone), { projectId: "p1", sessionId: "s2" });
  assert.deepEqual(remoteDeletionRecovery(snapshot([]), gone), { projectId: "p1", sessionId: null });
  // The machine still lists it: nothing is recovered, and a session of the same id on another machine is not it.
  assert.equal(remoteDeletionRecovery(snapshot([row("s1")]), gone), undefined);
  assert.deepEqual(remoteDeletionRecovery(snapshot([row("s1", { machineId: "nas" })]), gone), { projectId: "p1", sessionId: "s1" });
  assert.equal(remoteDeletionRecovery({ ...snapshot([]), configured: false }, gone), undefined);
});
