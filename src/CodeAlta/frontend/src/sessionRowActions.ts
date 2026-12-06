import type { WorkspaceProject, WorkspaceSession } from "#neoastra";
import { inCloud } from "./cloudSessions/cloudSessions";
import { commandDefinitions, commandKeys, isMacPlatform, resolveCommandKey } from "./commandRegistry";

export type SessionMenuTarget = { id: string; projectId: string | null; hostEpoch: string | null };
export type SessionAction = "open" | "rename" | "fork" | "delete" | "archive" | "remote-control" | "continue-here" | "move" | "space"
  // A Claude Code session opened in VS Code or a terminal (claudeCodeOpen/claudeCodeOpen.ts).
  | "open-vs-code" | "copy-resume-command" | "run-in-terminal";

export function sessionActionAccess(row: WorkspaceSession, target: SessionMenuTarget,
  scope: string | null, project: WorkspaceProject | undefined, hostEpoch: string | null,
  owned: boolean, canMutate: boolean, busy: boolean, uncertain: boolean) {
  const open = row.id === target.id && target.projectId === scope
    && target.hostEpoch === hostEpoch;
  // Unknown, cross-project or omitted-project headers never authorize a menu mutation.
  const exactScope = scope === null
    ? row.scopeKind === "global" && row.projectId === null && !!row.workspacePath
    : row.scopeKind === "project" && row.projectId === scope && !!project && !project.archived
      && project.id === scope && row.workspacePath === project.path;
  const mutate = open && exactScope && owned && !!hostEpoch && canMutate && !busy && !uncertain;
  // Remote Control acts on the session's provider: the same authority as a change of the session.
  // A fork leaves the session as it is, and is made while it works; it creates a session in the same scope.
  // Only the session of a project moves to another project; a chat and a session of a project move to another space.
  // Opening a Claude Code session in VS Code or a terminal closes the process CodeAlta keeps for it: a change of the
  // session too. Copying the command that resumes it asks the host to close that process as well, which it refuses
  // while the session works, and copies all the same: the session of an owned window is enough.
  const read = open && exactScope && owned && !!hostEpoch;
  // A session of a paired machine is opened and driven from its tab; what changes it in the catalog (a rename, a fork,
  // an archive, a move) is done on its machine. The machine deletes it when asked, as it starts one when asked: its
  // catalog is not this computer's, so no scope of this window and no right to change this catalog is needed.
  if (row.machineId) return { open, rename: false, fork: false, delete: open && owned && !!hostEpoch && !busy && !uncertain, archive: false, "remote-control": false, "continue-here": false, move: false, space: false,
    "open-vs-code": false, "copy-resume-command": false, "run-in-terminal": false };
  // A session that runs in the cloud has no conversation here yet: what acts on it (a fork, Remote Control, a move of
  // its folder) waits until it is continued here.
  const cloud = inCloud(row);
  const local = mutate && !cloud;
  return { open, rename: mutate, fork: local, delete: mutate, archive: mutate, "remote-control": local, "continue-here": mutate && cloud && !row.cloud?.continuing, move: local && scope !== null, space: mutate,
    "open-vs-code": mutate, "copy-resume-command": read, "run-in-terminal": mutate };
}

/**
 * Whether the row of a session can be dragged onto another project: a session of the exact scope of its project, on
 * an owned host that can change sessions now.
 */
export function sessionMoveAccess(row: WorkspaceSession, project: WorkspaceProject | undefined, hostEpoch: string | null,
  owned: boolean, canMutate: boolean, busy: boolean, uncertain: boolean) {
  return !!project && !project.archived && row.scopeKind === "project" && row.projectId === project.id && row.workspacePath === project.path
    && owned && !!hostEpoch && canMutate && !busy && !uncertain && !inCloud(row);
}

/** A secondary click opens the menu, but need not focus the button under the pointer. */
export function keepPromptOnContextClick(event: { button: number; ctrlKey: boolean; preventDefault: () => void }) {
  if ((event.button === 2 || event.ctrlKey && isMacPlatform()) && document.activeElement?.closest("#session-prompt")) event.preventDefault();
}

export function isSessionContextKey(key: string, shiftKey: boolean, composing: boolean, editing: boolean) {
  return !composing && !editing && (key === "ContextMenu" || key === "F10" && shiftKey);
}

/** Fork and Archive on a focused Explorer row act on that row. */
export function sessionRowShortcut(event: Readonly<{ key: string; altKey: boolean; ctrlKey: boolean; metaKey: boolean; shiftKey: boolean; repeat: boolean }>,
  composing: boolean, mac = isMacPlatform()): "fork" | "archive" | null {
  if (event.repeat || composing) return null;
  const command = resolveCommandKey(event, false, "none", mac).command;
  return command === "fork" ? "fork" : command === "archiveSession" ? "archive" : null;
}

const actionCommands = { rename: "renameSession", delete: "deleteSession", fork: "fork", archive: "archiveSession" } as const;

export function sessionRowGesture(action: keyof typeof actionCommands, mac = isMacPlatform()): string {
  const id = actionCommands[action];
  return commandKeys(commandDefinitions.find(command => command.id === id)!, mac)[0];
}

/**
 * Whether the keyboard is on the row of a session (its own button, in a list that marks its rows with
 * `data-session-keys`), where the keys of {@link sessionRowShortcut} act on the session of that row.
 */
export function isSessionRowKeyTarget(target: Element | null): boolean {
  const row = target?.parentElement;
  return !!row && row.hasAttribute("data-session-keys") && row.firstElementChild === target;
}

export function menuFocusIndex(key: string, current: number, count: number): number | null {
  if (count === 0) return null;
  if (key === "Home") return 0;
  if (key === "End") return count - 1;
  if (current < 0 && key === "ArrowUp") return count - 1;
  if (current < 0 && key === "ArrowDown") return 0;
  if (key === "ArrowDown") return (current + 1 + count) % count;
  if (key === "ArrowUp") return (current - 1 + count) % count;
  return null;
}

export function restoreSessionMenuFocus(origin: { isConnected: boolean; focus: () => void } | null) {
  if (origin?.isConnected) origin.focus();
}
