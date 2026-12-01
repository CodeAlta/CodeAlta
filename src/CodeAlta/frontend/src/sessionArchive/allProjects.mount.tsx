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
  session("tests", "Write the tests", "2026-11-09T10:00:00Z"),
  session("guide", "Write the guide", "2026-11-08T10:00:00Z", docs),
  session("review", "Review the parser", "2026-11-07T10:00:00Z"),
  session("check", "Check the lexer", "2026-11-06T10:00:00Z", { parentSessionId: "review" }),
  session("plan", "Plan the release", "2026-11-05T10:00:00Z"),
  session("notes", "Release notes", "2026-11-04T10:00:00Z", { ...docs, parentSessionId: "plan" }),
  session("chat", "Ask about tokens", "2026-11-03T10:00:00Z", { scopeKind: "global", projectId: null, workspacePath: null }),
  session("legacy", "Legacy cleanup", "2026-11-02T10:00:00Z", { projectId: "p3", workspacePath: "/legacy" }),
];
const archived = [
  session("old", "Old spike", "2026-10-01T10:00:00Z", { archived: true, archivedAt: "2026-10-03T10:00:00Z" }),
  session("old-docs", "Old outline", "2026-09-01T10:00:00Z", { ...docs, archived: true, archivedAt: "2026-10-02T10:00:00Z" }),
];
// The Docs project and the chats have older sessions the window was not given yet.
const snapshot = { configured: true, omittedChatSessions: 1, sessions, projectsTruncated: false, sessionsTruncated: false, displayTextTruncated: false,
  projects: [{ id: "p1", name: "Parser", path: "/parser", archived: false }, { id: "p2", name: "Docs", path: "/docs", archived: false, omittedSessions: 3 },
    { id: "p3", name: "Legacy", path: "/legacy", archived: true }] } as WorkspaceSnapshot;
const state = { archived: [] as string[][], restored: [] as string[][], removed: [] as string[][], wants: [] as (string | number | null)[][] };

let show: ((value: number | null) => void) | undefined;
function Fixture() {
  const [shown, setShown] = useState<number | null>(null);
  show = setShown;
  return <div className="ide-shell" style={{ display: "block", padding: 16 }}>
    {shown !== null && <SessionBrowser key={shown} snapshot={snapshot} projectId="p1" stale={false}
      open={() => true} close={() => setShown(null)}
      onWant={(scope, query, rows) => state.wants.push([scope === allProjects ? "all" : scope as string | null, query, rows])}
      archived={{ sessions: archived, busy: false, deleteAsks: true, restore: () => { }, info: () => { }, remove: async () => null }}
      checking={{ catalog: [...sessions, ...archived], busy: false, projectName: id => snapshot.projects.find(project => project.id === id)?.name ?? id,
        archive: async rows => { state.archived.push(rows.map(row => row.id)); return rows.map(row => row.id); },
        restore: async rows => { state.restored.push(rows.map(row => row.id)); return rows.map(row => row.id); },
        remove: async rows => { state.removed.push(rows.map(row => row.id)); return { deleted: rows.map(row => row.id), error: null }; } }} />}
  </div>;
}

let revision = 0;
Object.assign(window, { allProjectsFixture: { state, show() { flushSync(() => show!(++revision)); } } });
createRoot(document.getElementById("root")!).render(<StrictMode>
  <ShellLanguageContext.Provider value={{ locale: "en", choice: "en", setLanguage: () => { } }}><Fixture /></ShellLanguageContext.Provider>
</StrictMode>);
