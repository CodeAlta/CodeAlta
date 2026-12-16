import type { WorkspaceSession, WorkspaceSnapshot } from "#neoastra";
import { translate } from "./localization";

export type WorkspaceState =
  | { kind: "loading" }
  | { kind: "unconfigured" }
  | { kind: "ready"; snapshot: WorkspaceSnapshot }
  | { kind: "error"; message: string };

export async function loadWorkspace(
  invoke: (request: object, options: { signal: AbortSignal; timeoutMilliseconds: number }) => Promise<WorkspaceSnapshot>,
  signal: AbortSignal,
  publish: (state: WorkspaceState) => void,
): Promise<void> {
  if (signal.aborted) return;
  publish({ kind: "loading" });
  try {
    const snapshot = await invoke({}, { signal, timeoutMilliseconds: 30_000 });
    if (signal.aborted) return;
    publish(snapshot.configured ? { kind: "ready", snapshot } : { kind: "unconfigured" });
  } catch {
    if (signal.aborted) return;
    publish({ kind: "error", message: "The catalog snapshot could not be loaded. Check access to the trusted copy and its cache, then close this window and relaunch. No alternate session scan was used." });
  }
}

export function sessionsForProject(snapshot: WorkspaceSnapshot, projectId: string | null) {
  if (projectId !== null) {
    const project = snapshot.projects.find(value => value.id === projectId);
    return project ? snapshot.sessions.filter(value => value.scopeKind === "project"
      ? value.projectId === projectId && value.workspacePath === project.path
      : value.scopeKind !== "global" && value.workspacePath === project.path) : [];
  }
  const knownPaths = new Set(snapshot.projects.map(value => value.path));
  const knownIds = new Set(snapshot.projects.map(value => value.id));
  return snapshot.sessions.filter(value => value.scopeKind === "global" || (value.scopeKind === "project"
    ? !knownIds.has(value.projectId ?? "") || !snapshot.projects.some(project => project.id === value.projectId
        && project.path === value.workspacePath) : !value.workspacePath || !knownPaths.has(value.workspacePath)));
}

/**
 * Structural identity of what the Explorer shows for a snapshot, excluding session activity times (`updatedAt`).
 * Used to tell structural list changes (added/removed/renamed/moved sessions, sub-sessions, labels, models)
 * apart from activity-only timestamp updates so background turns do not cancel in-flight creation/modal flows.
 */
export function sessionListStructureSignature(snapshot: WorkspaceSnapshot): string {
  return JSON.stringify([snapshot.projects.map(project => [project.id, project.name, project.path, project.archived, project.parentId ?? null, project.subPath ?? null,
    project.repositoryName ?? null, project.secure ?? null, project.noRepository ?? null, project.omittedSessions ?? 0, project.artifact ?? null, project.artifactIcon ?? null, project.artifactColor ?? null]),
    // What "Show more" counts of the sessions the lists leave out, and whether more of them can be asked for.
    snapshot.omittedChatSessions ?? 0, snapshot.wantedTruncated === true,
    snapshot.sessions.map(session => [session.id, session.title, session.parentSessionId, session.scopeKind, session.projectId, session.workspacePath,
      session.machineId ?? null, session.spaceId ?? null, session.createdAt ?? null, session.providerKey ?? null,
      session.worktreePath, session.worktreeMissing, session.rewindCount, session.forkedFromSessionId, session.forkKind, session.archived, session.providerConversation === true,
      session.labels?.join(",") ?? "", session.modelId ?? "", session.reasoningEffort ?? "", session.remoteState ?? "", session.remoteQueuedPosition ?? ""])
      .sort((a, b) => String(a[0]).localeCompare(String(b[0])))]);
}

/**
 * Full signature of what the Explorer shows of a snapshot's projects and sessions, including each session's
 * activity time (`updatedAt`). Any change to displayed rows, relative timestamps, or recency ordering produces
 * a new signature; preventing live competing sessions from jumping under the pointer is handled in one place
 * by `calmOrder.ts` rather than by suppressing timestamp updates here.
 */
export function sessionListSignature(snapshot: WorkspaceSnapshot, structure = sessionListStructureSignature(snapshot)): string {
  return structure + JSON.stringify(snapshot.sessions.map(session => [session.id, session.updatedAt ?? ""])
    .sort((a, b) => String(a[0]).localeCompare(String(b[0]))));
}

/** Classify both background and on-demand reads without sorting and serializing each structure twice. */
export function sessionListChange(shown: WorkspaceSnapshot, fresh: WorkspaceSnapshot, archivedChanged = false): "structure" | "activity" | null {
  if (archivedChanged) return "structure";
  const structure = sessionListStructureSignature(shown);
  if (structure !== sessionListStructureSignature(fresh)) return "structure";
  return sessionListSignature(shown, structure) === sessionListSignature(fresh, structure) ? null : "activity";
}

/**
 * What the window lists of a snapshot: an archived session is left out of the Explorer, the tabs and the search,
 * and found in the archived sessions until it is restored. The same snapshot when nothing is archived.
 */
export function withoutArchived(snapshot: WorkspaceSnapshot): WorkspaceSnapshot {
  return snapshot.sessions.some(session => session.archived) ? { ...snapshot, sessions: snapshot.sessions.filter(session => !session.archived) } : snapshot;
}

/** The archived sessions of a snapshot, the one archived last first. */
export function archivedSessions(snapshot: WorkspaceSnapshot): WorkspaceSession[] {
  const time = (session: WorkspaceSession) => Date.parse(session.archivedAt ?? session.updatedAt) || 0;
  return snapshot.sessions.filter(session => session.archived).sort((left, right) => time(right) - time(left));
}

/** What the window says of the project files of the catalog it could not read, whose projects are not listed; null when there is none. */
export function unreadableProjectsNotice(snapshot: WorkspaceSnapshot, locale: string): string | null {
  const files = snapshot.unreadableProjectFiles ?? [];
  if (files.length === 0) return null;
  return files.length === 1
    ? translate(locale, "The project file {file} cannot be read, so its project is not listed.", { file: files[0] })
    : translate(locale, "These project files cannot be read, so their projects are not listed: {files}", { files: files.join(", ") });
}

/**
 * How many older rows a list of the Explorer has that the snapshot leaves out: those of a project, or the chats (null).
 * "Show more" counts them with the rows it hides, and asks for them: they are never taken for sessions that are gone.
 */
export function omittedSessions(snapshot: WorkspaceSnapshot, projectId: string | null): number {
  return (projectId === null ? snapshot.omittedChatSessions : snapshot.projects.find(project => project.id === projectId)?.omittedSessions) ?? 0;
}

export function workspaceNotice(snapshot: WorkspaceSnapshot): string | null {
  if (!snapshot.projectsTruncated && !snapshot.sessionsTruncated && !snapshot.displayTextTruncated) return null;
  return "Display limits applied (up to 1000 projects, and the newest sessions of each list, with a wire-size limit); some labels may be shortened. Older sessions are listed when a list is extended or a search finds them. Sessions whose projects are omitted appear under Chats.";
}
