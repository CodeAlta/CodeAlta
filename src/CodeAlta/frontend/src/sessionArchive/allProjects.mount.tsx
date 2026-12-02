// Disposable page: the production browser of the saved sessions on every project of a space, with the answers the test gives it.
import { StrictMode, useState } from "react";
import { flushSync } from "react-dom";
import { createRoot } from "react-dom/client";
import type { WorkspaceSession, WorkspaceSnapshot } from "#neoastra";
import { SessionBrowser } from "../SavedSessionBrowser";
import { allProjects } from "../sessionBrowser";
import { ShellLanguageContext } from "../shellLanguage";

const session = (id: string, title: string, updatedAt: string, changes: Partial<WorkspaceSession> = {}): WorkspaceSession => ({
  id, title, fullTitle: title, fullTitleTruncated: false, workspacePath: "/parser", providerKey: "codex", updatedAt,
  createdAt: "2026-11-01T09:00:00Z", parentSessionId: null, scopeKind: "project", projectId: "p1", lineageIssue: null, messageCount: 2,
  automationId: null, worktreePath: null, worktreeRoot: null, worktreeName: null, worktreeMissing: false, forkedFromSessionId: null,
  forkedFromTitle: null, forkKind: null, forkTurnCount: 0, rewindCount: 0, archived: false, archivedAt: null, spaceId: null, ...changes,
});
const docs = { projectId: "p2", workspacePath: "/docs" };
// The newest first: Plan has a child in the Docs project, a chat, and a session of an archived project.
const sessions = [
  session("tests", "Write the tests", "2026-11-09T10:00:00Z", { labels: ["audit/daily"] }),
  session("guide", "Write the guide", "2026-11-08T10:00:00Z", { ...docs, labels: ["audit/docs"] }),
  session("review", "Review the parser", "2026-11-07T10:00:00Z"),
  session("check", "Check the lexer", "2026-11-06T10:00:00Z", { parentSessionId: "review" }),
  session("plan", "Plan the release", "2026-11-05T10:00:00Z"),
  session("notes", "Release notes", "2026-11-04T10:00:00Z", { ...docs, parentSessionId: "plan" }),
  session("chat", "Ask about tokens", "2026-11-03T10:00:00Z", { scopeKind: "global", projectId: null, workspacePath: null }),
  session("legacy", "Legacy cleanup", "2026-11-02T10:00:00Z", { projectId: "p3", workspacePath: "/legacy" }),
  session("remote", "Remote build", "2026-11-01T10:00:00Z", { machineId: "mac-mini" }),
];
const extraOlder = [
  session("older-doc", "Older docs pass", "2026-10-20T10:00:00Z", docs),
];
const archived = [
  session("old", "Old spike", "2026-10-01T10:00:00Z", { archived: true, archivedAt: "2026-10-03T10:00:00Z" }),
  session("old-docs", "Old outline", "2026-09-01T10:00:00Z", { ...docs, archived: true, archivedAt: "2026-10-02T10:00:00Z" }),
  session("old-legacy", "Old legacy", "2026-08-01T10:00:00Z", { projectId: "p3", workspacePath: "/legacy", archived: true, archivedAt: "2026-10-01T10:00:00Z" }),
];
// The Docs project and the chats have older sessions the window was not given yet.
const baseSnapshot = { configured: true, omittedChatSessions: 1, sessions, projectsTruncated: false, sessionsTruncated: false, displayTextTruncated: false,
  projects: [{ id: "p1", name: "Parser", path: "/parser", archived: false }, { id: "p2", name: "Docs", path: "/docs", archived: false, omittedSessions: 3 },
    { id: "p3", name: "Legacy", path: "/legacy", archived: true }] } as WorkspaceSnapshot;
const state = { archived: [] as string[][], restored: [] as string[][], removed: [] as string[][], wants: [] as (string | number | null)[][],
  singleRestored: [] as string[], singleInfo: [] as string[] };

let show: ((value: number | null) => void) | undefined;
let setTruncated: ((value: boolean) => void) | undefined;
function Fixture() {
  const [shown, setShown] = useState<number | null>(null);
  const [loadedExtra, setLoadedExtra] = useState(false);
  const [wantedTruncated, setWantedTruncated] = useState(false);
  show = setShown;
  setTruncated = setWantedTruncated;
  const currentSessions = loadedExtra ? [...sessions, ...extraOlder] : sessions;
  const snapshot = { ...baseSnapshot, sessions: currentSessions, wantedTruncated: wantedTruncated || undefined,
    projects: baseSnapshot.projects.map(p => p.id === "p2" ? { ...p, omittedSessions: loadedExtra ? 2 : 3 } : p) } as WorkspaceSnapshot;
  return <div className="ide-shell" style={{ display: "block", padding: 16 }}>
    {shown !== null && <SessionBrowser key={shown} snapshot={snapshot} projectId="p1" stale={false}
      open={() => true} close={() => setShown(null)}
      onWant={(scope, query, rows) => {
        state.wants.push([scope === allProjects ? "all" : scope as string | null, query, rows]);
        if (scope === allProjects && rows > 200) setLoadedExtra(true);
      }}
      archived={{ sessions: archived, busy: false, deleteAsks: true,
        restore: row => { state.singleRestored.push(row.id); },
        info: row => { state.singleInfo.push(row.id); },
        remove: async () => null }}
      checking={{ catalog: [...currentSessions, ...archived], busy: false, projectName: id => snapshot.projects.find(project => project.id === id)?.name ?? id,
        archive: async rows => { state.archived.push(rows.map(row => row.id)); return rows.map(row => row.id); },
        restore: async rows => { state.restored.push(rows.map(row => row.id)); return rows.map(row => row.id); },
        remove: async rows => { state.removed.push(rows.map(row => row.id)); return { deleted: rows.map(row => row.id), error: null }; } }} />}
  </div>;
}

let revision = 0;
Object.assign(window, { allProjectsFixture: { state, show() { flushSync(() => show!(++revision)); }, setTruncated(value: boolean) { flushSync(() => setTruncated!(value)); } } });
createRoot(document.getElementById("root")!).render(<StrictMode>
  <ShellLanguageContext.Provider value={{ locale: "en", choice: "en", setLanguage: () => { } }}><Fixture /></ShellLanguageContext.Provider>
</StrictMode>);
