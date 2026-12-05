import type { WorkspaceSession, WorkspaceSnapshot, WorkspaceWantedList, WorkspaceWantedSearch } from "#neoastra";
import { hasLabelWords, splitLabelWords } from "./labels/labels";
import { sessionTreeRows } from "./sessionBrowserSelection";
import { resolveSessionTab, type SessionTab } from "./sessionTabs";

export const browserLimit = 200;

/** Every project of the space shown, with its chats: the scope of the session browser that shows them all. */
export const allProjects: Readonly<{ all: true }> = Object.freeze({ all: true });

/** What the session browser shows: the sessions of a project by its id, the chats (null), or those of every project. */
export type BrowserScope = string | null | typeof allProjects;

/** Whether a session is in a scope of the browser. Every project is those the snapshot has, the projects of the space shown. */
export function browserScopeHas(snapshot: WorkspaceSnapshot, scope: BrowserScope): (row: WorkspaceSession) => boolean {
  if (scope === allProjects) {
    const projects = new Set(snapshot.projects.map(project => project.id));
    return row => row.scopeKind === "global" ? row.projectId === null : row.scopeKind === "project" && row.projectId !== null && projects.has(row.projectId);
  }
  return row => scope === null ? row.scopeKind === "global" && row.projectId === null : row.scopeKind === "project" && row.projectId === scope;
}

/**
 * A row of the browser: the session, the tab that opens it in its own scope, whether that tab is the session the snapshot
 * has, whether its project is archived (read-only), and whether it belongs to a paired machine (not locally mutable).
 */
export function browserRow(snapshot: WorkspaceSnapshot, row: WorkspaceSession) {
  const projectId = row.scopeKind === "project" ? row.projectId : null;
  const tab: SessionTab = { sessionId: row.id, projectId, path: row.workspacePath };
  const readOnly = projectId !== null && !!snapshot.projects.find(project => project.id === projectId)?.archived;
  const remote = !!row.machineId;
  return { row, tab, valid: !!resolveSessionTab(snapshot, tab), readOnly, remote };
}

export function browseSessions(snapshot: WorkspaceSnapshot, scope: BrowserScope, query: string) {
  const needle = query.slice(0, 256).trim().toLocaleLowerCase();
  const scoped = snapshot.sessions.filter(browserScopeHas(snapshot, scope));
  const matched = scoped.filter(row => `${row.fullTitle}\n${row.title}\n${row.id}`.toLocaleLowerCase().includes(needle));
  const rows = matched.slice(0, browserLimit).map(row => browserRow(snapshot, row));
  return { rows, loaded: scoped.length, matched: matched.length, hidden: Math.max(0, matched.length - rows.length),
    incomplete: snapshot.projectsTruncated || snapshot.sessionsTruncated || snapshot.displayTextTruncated };
}

/**
 * The sessions of a scope as the browser shows them: a tree of all of them, each match of the search with the whole tree
 * it belongs to, then at most `limit` rows. `matched` counts what the search finds, `shownMatches` those the rows
 * show, and `hidden` the matches the limit leaves out. In every project, a session is under its parent of another project.
 */
export function browseTree(snapshot: WorkspaceSnapshot, scope: BrowserScope, query: string, compare: (a: WorkspaceSession, b: WorkspaceSession) => number,
  limit = browserLimit) {
  // A word `label:audit` keeps the sessions with a label whose id starts with `audit`; the rest is looked for as one text.
  const typed = query.slice(0, 256).trim().toLocaleLowerCase();
  const { words, labels } = splitLabelWords(typed.split(/\s+/u).filter(Boolean));
  const needle = labels.length ? words.join(" ") : typed;
  const scoped = snapshot.sessions.filter(browserScopeHas(snapshot, scope));
  const matched = needle || labels.length ? new Set(scoped.filter(row => hasLabelWords(row, labels)
    && `${row.fullTitle}\n${row.title}\n${row.id}`.toLocaleLowerCase().includes(needle)).map(row => row.id)) : null;
  const rows = sessionTreeRows(scoped, matched, compare).slice(0, limit).map(node => ({ ...browserRow(snapshot, node.session), depth: node.depth, match: node.match }));
  const total = matched ? matched.size : scoped.length;
  const shownMatches = rows.filter(item => item.match).length;
  return { rows, matched: total, shownMatches, hidden: Math.max(0, total - shownMatches),
    incomplete: snapshot.projectsTruncated || snapshot.sessionsTruncated || snapshot.displayTextTruncated };
}

/**
 * How many older rows of a scope the snapshot leaves out: "Show more" counts them and asks for them. Every project counts
 * those of each project and of the chats.
 */
export function browserOmitted(snapshot: WorkspaceSnapshot, scope: BrowserScope): number {
  if (scope === allProjects) return snapshot.projects.reduce((sum, project) => sum + (project.omittedSessions ?? 0), snapshot.omittedChatSessions ?? 0);
  return (scope === null ? snapshot.omittedChatSessions : snapshot.projects.find(project => project.id === scope)?.omittedSessions) ?? 0;
}

/**
 * What the browser asks the host for: the rows it shows of its scope, and what is typed. Every project is one list and one
 * search, whatever the number of projects: the host has a bound on the lists it extends.
 */
export function browserWants(scope: BrowserScope, text: string, rows: number): Readonly<{ list: WorkspaceWantedList; search: WorkspaceWantedSearch | null }> {
  const all = scope === allProjects;
  const projectId = all ? null : scope as string | null;
  return { list: { projectId, count: rows, ...(all ? { all } : {}) },
    search: text ? { text, scoped: !all, projectId, ...(all ? { all } : {}) } : null };
}

export function browserActivation(snapshot: WorkspaceSnapshot | undefined, tab: SessionTab, capturedRevision: number, currentRevision: number): boolean {
  return capturedRevision === currentRevision && !!snapshot && !!resolveSessionTab(snapshot, tab);
}
