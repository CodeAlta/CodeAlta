import type { MachineDeleteSessionRequest, MachineDeleteSessionResult, WorkspaceSession, WorkspaceSnapshot } from "#neoastra";
import type { MessageKey } from "../localization";
import { sessionDeletionMessage } from "../sessionDeletion";
import { sessionsForProject } from "../workspace";

type Invoke = (request: MachineDeleteSessionRequest, options: { timeoutMilliseconds: number }) => Promise<MachineDeleteSessionResult>;

export type RemoteSessionDeletion = Readonly<{ kind: "deleted" }> | Readonly<{ kind: "error"; code: string; message: string | null }>;

/**
 * Asks the machine a session runs on to delete it, as its own window would: the machine refuses a session that was
 * renamed since, one that works or has children, and a device that may not start sessions there. A reply that does not
 * come is not a refusal: nothing is known of the session, and the caller must not retry.
 */
export async function deleteRemoteSession(invoke: Invoke, epoch: string | null | undefined, session: WorkspaceSession, requestId: string): Promise<RemoteSessionDeletion> {
  if (!epoch || !session.machineId) return { kind: "error", code: "unconfigured", message: null };
  try {
    const reply = await invoke({ expectedEpoch: epoch, machineId: session.machineId, clientRequestId: requestId, sessionId: session.id, confirmedTitle: session.title },
      { timeoutMilliseconds: 60_000 });
    if (!reply) return { kind: "error", code: "delete_unconfirmed", message: null };
    if (reply.status === "ok") return { kind: "deleted" };
    // The words of the protocol ("No handler for this method.") add nothing to the sentence of this code.
    return { kind: "error", code: reply.status, message: reply.status === "method_not_found" ? null : reply.message ?? null };
  } catch { return { kind: "error", code: "delete_unconfirmed", message: null }; }
}

/** Why a session of a machine was not deleted, in words. */
export function remoteDeletionMessage(code: string): MessageKey {
  switch (code) {
    case "forbidden": case "not_allowed": return "This computer may not delete sessions on that machine.";
    case "offline": case "connecting": case "machine_offline": return "The machine does not answer.";
    case "unauthorized": return "The machine refused this computer.";
    case "not_found": return "This machine is no longer paired.";
    case "node.stopping": return "The machine is stopping.";
    // Its menu lists children of this computer only: the ones of that machine are deleted there.
    case "has_children": return "This session has child sessions on its machine. Delete them there first.";
    // A machine on a version without the call: it ran nothing, so the generic "may have completed" would mislead.
    case "method_not_found": return "This machine runs a version of CodeAlta that cannot delete a session from here: nothing was deleted. Update it, then try again.";
    default: return sessionDeletionMessage(code);
  }
}

/**
 * The session to show once one of a machine is deleted, from the list read after: the first one left in its scope. Null
 * when the machine still lists the session, or none is left; the caller then shows the list as it is.
 */
export function remoteDeletionRecovery(snapshot: WorkspaceSnapshot, deleted: WorkspaceSession) {
  if (!snapshot.configured || snapshot.sessions.some(session => session.id === deleted.id && session.machineId === deleted.machineId)) return undefined;
  const projectId = deleted.scopeKind === "project" ? deleted.projectId : null;
  return { projectId, sessionId: sessionsForProject(snapshot, projectId)[0]?.id ?? null };
}
