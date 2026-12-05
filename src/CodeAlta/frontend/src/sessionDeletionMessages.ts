import type { MessageKey } from "./localization";

/** Why the node refused a deletion, or why its outcome is unknown. */
export function remoteDeletionMessage(code: string): MessageKey {
  switch (code) {
    case "forbidden": case "not_allowed": return "This computer may not delete sessions on that machine.";
    case "offline": case "connecting": case "machine_offline": return "The machine does not answer.";
    case "unauthorized": case "unauthenticated": return "The machine refused this computer.";
    case "not_found": return "This machine is no longer paired.";
    case "node.stopping": return "The machine is stopping.";
    case "has_children": return "This session has child sessions on its machine. Delete them there first.";
    case "method_not_found": return "This machine runs a version of CodeAlta that cannot delete a session from here: nothing was deleted. Update it, then try again.";
    default: return sessionDeletionMessage(code);
  }
}

/** Why a session deletion was refused, or why its outcome is unknown. */
export function sessionDeletionMessage(code: string): MessageKey {
  switch (code) {
    case "unconfigured": return "Deleting sessions requires an owned host.";
    case "invalid_confirmation": case "invalid_params": case "invalid_request":
      return "The title of this session could not be confirmed. Refresh the sessions and try again.";
    case "scope_missing": case "session_missing": case "session.not_found":
      return "The session, title or project changed. Refresh before deciding whether to delete.";
    case "run_active": return "This session is running a turn. Stop it or wait for it to end, then delete.";
    case "queue_draining": return "This session is starting a prompt of its queue. Wait for that turn to end, then delete.";
    case "queue_pending": return "A prompt is queued in this session. Send or remove it first.";
    case "session_in_use": case "remote_control": case "background_running":
      return "The session is working or being changed. Wait until it is idle, then try again.";
    case "transition_pending": return "CodeAlta is still attaching or detaching this session. Try again in a moment; if this goes on, restart CodeAlta.";
    case "reattached": return "This session was attached again while it was being deleted. Try again.";
    case "held_elsewhere": return "Another process runs this session. Delete it once that ends.";
    case "session_moved": return "This session moved to another machine, or is moving there. It cannot be deleted here.";
    case "cloud_work": return "This session is being brought back from the cloud, or sent a message there. Wait for that to end, then delete.";
    case "has_children": return "This session has child sessions, and Delete removes one session only. Its menu shows them, with the choice to delete them with it.";
    case "stale_epoch": return "The host changed. Reload before deleting.";
    case "busy": case "server_busy": return "A session operation is in progress. Nothing was deleted.";
    case "closed": return "The host is closing; deletion was not admitted.";
    default: return "Deletion may have completed. Refresh and inspect the catalog; no retry will be sent.";
  }
}
