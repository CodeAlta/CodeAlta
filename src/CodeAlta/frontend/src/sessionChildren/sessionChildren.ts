// The sessions below a session, wherever they are, and their deletion with it.
import type { WorkspaceDeleteSessionTreeRequest, WorkspaceDeleteSessionTreeResponse, WorkspaceSession, WorkspaceSessionChild,
  WorkspaceSessionChildrenRequest, WorkspaceSessionChildrenResponse } from "#neoastra";
import type { MessageKey } from "../localization";
import type { RemoteSessionDeletion } from "../machines/remoteSessionDeletion";
import type { RenameTarget } from "../sessionRename";
import { remoteDeletionMessage } from "../sessionDeletionMessages";

type ReadInvoke = (request: WorkspaceSessionChildrenRequest, options: { timeoutMilliseconds: number }) => Promise<WorkspaceSessionChildrenResponse>;
type DeleteInvoke = (request: WorkspaceDeleteSessionTreeRequest, options: { timeoutMilliseconds: number }) => Promise<WorkspaceDeleteSessionTreeResponse>;

/** A session with the sessions below it, as the host read them. */
export type SessionChildren = Readonly<{
  root: WorkspaceSession;
  rootAtWork: boolean;
  /** The tree read from the top: each child follows the session it is shown under. */
  children: readonly WorkspaceSessionChild[];
  /** Every descendant, shown or not: what a deletion of the tree confirms. */
  descendantIds: readonly string[];
  direct: number;
  total: number;
  /** Includes descendants below the row limit. */
  activeChildCount: number;
  /** Some descendants are not in `children`. */
  truncated: boolean;
}>;

export type SessionChildrenRead = Readonly<{ kind: "read"; value: SessionChildren }> | Readonly<{ kind: "error"; code: string }>;

/** Reads the sessions below a session from the host: across projects, chats and spaces. */
export async function readSessionChildren(invoke: ReadInvoke, epoch: string | null | undefined, sessionId: string): Promise<SessionChildrenRead> {
  if (!epoch) return { kind: "error", code: "unconfigured" };
  try {
    const reply = await invoke({ expectedHostEpoch: epoch, sessionId }, { timeoutMilliseconds: 30_000 });
    if (!reply || reply.hostEpoch !== epoch || reply.sessionId !== sessionId) return { kind: "error", code: "read_failed" };
    if (reply.status !== "ok" || !reply.root) return { kind: "error", code: reply.status === "ok" ? "read_failed" : reply.status };
    return { kind: "read", value: { root: reply.root, rootAtWork: reply.rootAtWork, children: reply.children, descendantIds: reply.descendantIds,
      direct: reply.directCount, total: reply.totalCount, activeChildCount: reply.activeChildCount ?? 0, truncated: reply.truncated } };
  } catch { return { kind: "error", code: "read_failed" }; }
}

/**
 * The sessions a deletion of the tree deletes, as the window knows them: those it shows, and the descendants it does
 * not show that `sessions` lists, so that none of them is taken for a session outside the tree.
 */
export function treeSessions(tree: SessionChildren, sessions: readonly WorkspaceSession[]): readonly WorkspaceSession[] {
  const shown = [tree.root, ...tree.children.map(child => child.session)];
  const ids = new Set(shown.map(session => session.id));
  const hidden = new Set(tree.descendantIds.filter(id => !ids.has(id)));
  return [...shown, ...sessions.filter(session => hidden.has(session.id))];
}

/** The sessions of the tree that something goes on in: the session itself included. */
export function sessionsAtWork(tree: SessionChildren): readonly WorkspaceSession[] {
  return [...(tree.rootAtWork ? [tree.root] : []), ...tree.children.filter(child => child.atWork).map(child => child.session)];
}

/**
 * How many descendants of the tree are of this computer: the host counts those of other machines in `total` and shows
 * them, but gives the identities of its own only, which a deletion of the tree confirms.
 */
export function localDescendantCount(tree: SessionChildren): number {
  return tree.total - remoteChildren(tree).length;
}

/** The sessions below the session that run on other machines, which those machines delete. */
export function remoteChildren(tree: SessionChildren): readonly WorkspaceSessionChild[] {
  return tree.children.filter(child => child.session.machineId);
}

/**
 * Whether the tree can be deleted in one go: it has descendants, the host listed those of this computer all, and
 * nothing goes on in any of them. A run is never stopped to delete its session.
 */
export function treeDeletable(tree: SessionChildren): boolean {
  return tree.total > 0 && tree.descendantIds.length === localDescendantCount(tree) && !tree.activeChildCount && sessionsAtWork(tree).length === 0;
}

/**
 * `kept` lists the sessions of machines that cannot delete from here (a version without the call): they stay there.
 * `remote` says the session that blocked the deletion, `blocking`, runs on another machine, and `code` is that machine's.
 */
export type SessionTreeDeletion = Readonly<{ kind: "deleted"; deleted: readonly string[]; kept: readonly string[] }>
  | Readonly<{ kind: "error"; code: string; deleted: readonly string[]; blocking: string | null; remote?: true }>;

/** A refusal after a deletion must not be reported as if nothing happened. */
export function sessionTreeFailureMessages(result: Extract<SessionTreeDeletion, { kind: "error" }>): readonly MessageKey[] {
  const reason = result.remote ? remoteDeletionMessage(result.code) : sessionTreeMessage(result.code);
  if (!result.deleted.length || result.code === "delete_partial") return [reason];
  const partial = sessionTreeMessage("delete_partial");
  return ["busy", "server_busy", "closed", "unconfigured"].includes(result.code) ? [partial] : [partial, reason];
}

/**
 * Deletes a session with the sessions below it, those the user saw: the host refuses when they changed, and when one
 * of them is at work. The session is named by its title as the list shows it, as Delete does. The sessions of other
 * machines go first, each deleted by its machine: one that refuses leaves the sessions of this computer whole, except a
 * machine that cannot delete at all, whose sessions are left where they are.
 */
export async function deleteSessionTree(invoke: DeleteInvoke, epoch: string | null | undefined, target: RenameTarget,
  tree: SessionChildren, deleteRemote: (session: WorkspaceSession) => Promise<RemoteSessionDeletion>): Promise<SessionTreeDeletion> {
  if (!epoch) return { kind: "error", code: "unconfigured", deleted: [], blocking: null };
  const remote: string[] = [];
  const kept: string[] = [];
  for (const child of remoteChildren(tree)) {
    const result = await deleteRemote(child.session);
    if (result.kind === "error" && result.code === "method_not_found") { kept.push(child.session.id); continue; }
    if (result.kind !== "deleted") return { kind: "error", code: result.code, deleted: remote, blocking: child.session.id, remote: true };
    remote.push(child.session.id);
  }
  const request: WorkspaceDeleteSessionTreeRequest = { expectedHostEpoch: epoch, scope: target.scope,
    projectId: target.scope === "project" ? target.projectId : null, projectPath: target.projectPath,
    sessionId: tree.root.id, confirmedTitle: tree.root.title, descendants: [...tree.descendantIds] };
  try {
    const reply = await invoke(request, { timeoutMilliseconds: 120_000 });
    if (!reply || reply.hostEpoch !== epoch || reply.sessionId !== tree.root.id)
      return { kind: "error", code: "delete_unconfirmed", deleted: remote, blocking: null };
    const deleted = [...remote, ...reply.deleted.filter(id => typeof id === "string")];
    if (reply.status === "ok") return { kind: "deleted", deleted, kept };
    return { kind: "error", code: reply.status, deleted, blocking: reply.blockingSessionId };
  } catch { return { kind: "error", code: "delete_unconfirmed", deleted: remote, blocking: null }; }
}

/** Why the child sessions could not be read or deleted, in the words of the window. */
export function sessionTreeMessage(code: string): MessageKey {
  switch (code) {
    case "descendants_changed": return "The child sessions changed. Check them again before deleting.";
    case "session_in_use": return "A session of this tree is at work. Wait for it to finish.";
    case "queue_pending": return "A session in this tree has queued prompts. Wait for them to send or remove them before deleting.";
    case "invalid_lineage": return "This session tree has conflicting parent links. Nothing was deleted.";
    case "session_missing": case "scope_missing": return "The session, its title or its project changed. Check it again before deleting.";
    case "delete_partial": return "Some sessions were deleted, then one could not be. The list shows what is left.";
    case "busy": return "A session operation is in progress. Nothing was deleted.";
    case "stale_epoch": return "The host changed. Reload before deleting.";
    case "closed": case "unconfigured": return "The host is closing. Nothing was deleted.";
    case "read_failed": return "The child sessions could not be read.";
    default: return "Deletion may have completed. Check the sessions again; nothing will be retried.";
  }
}
