import type { MachineDeleteSessionRequest, MachineDeleteSessionResult, WorkspaceSession, WorkspaceSnapshot } from "#neoastra";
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

/**
 * The session to show once one of a machine is deleted, from the list read after: the first one left in its scope. Null
 * when the machine still lists the session, or none is left; the caller then shows the list as it is.
 */
export function remoteDeletionRecovery(snapshot: WorkspaceSnapshot, deleted: WorkspaceSession) {
  if (!snapshot.configured || snapshot.sessions.some(session => session.id === deleted.id && session.machineId === deleted.machineId)) return undefined;
  const projectId = deleted.scopeKind === "project" ? deleted.projectId : null;
  return { projectId, sessionId: sessionsForProject(snapshot, projectId)[0]?.id ?? null };
}
