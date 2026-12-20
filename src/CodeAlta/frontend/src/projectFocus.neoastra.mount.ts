// Isolated project-opening bridge; no native host or user catalog is touched.
import type { WorkspaceDeleteProjectRequest, WorkspaceDeleteProjectResponse, WorkspaceDirectoryCompletionRequest, WorkspaceDirectoryCompletionResponse, WorkspaceMoveSessionRequest, WorkspaceMoveSessionResponse, WorkspaceOpenProjectRequest,
  WorkspaceOpenProjectResponse, WorkspaceProject, WorkspaceSnapshot } from "#neoastra";
import { workspace as fixtureWorkspace } from "./settingsShell.neoastra.mount";
export * from "./settingsShell.neoastra.mount";
// Optional shell/settings services remain unavailable, as in the browser demo.
export { neoRpcContractHash, startupConfig, gitIssues, pluginUi, canvases, documentation, agentPrompts, mcpServers, skills,
  globalConfig, providerLogin, providerUsage, managedPolicy, appUpdate, reminder, colorSchemes, terminals, automations, workflows, workItems, reviews, bookmarks, snippets, scenes, localSearch, issues, pullRequestPrompts, startPrompts, worktrees, externalEditors, mcpHost, network, machines, modelServers, secrets, fleetServer, mcpApps, artifacts, markdownLinks, settingsFiles, spaces, labels, subProjects, spaceIdentity, spaceLinks, speech, pseudonymizer, claudeCli, windows, sandboxSettings, cloudSessions, settings, memory } from "./demo-api";
// No native Git contact or approvals from a browser fixture.
export { plugins } from "./demo-api";
import { desktopShell as demoShell } from "./demo-api";

const imported: WorkspaceProject[] = [];
const imports: WorkspaceOpenProjectRequest[] = [];
const deletions: { request: WorkspaceDeleteProjectRequest; resolve: (reply: WorkspaceDeleteProjectResponse) => void }[] = [];
const moves: { request: WorkspaceMoveSessionRequest; resolve: (reply: WorkspaceMoveSessionResponse) => void }[] = [];
// The folder dialog of the test: it answers with `pick` and records what it was asked.
type ShellNotice = {
  kind: string; runningSessions: number; busyTerminals: number;
  projectId?: string | null; spaceId?: string | null;
  newSession?: { projectId: string | null; spaceId: string | null; prompt: string | null; externalLink: boolean; promptTruncated?: boolean; originalPromptLength?: number } | null;
  deepLinkConfirm?: { requestId: string; folder: string; spaceName: string | null; prompt: string | null; promptTruncated?: boolean; originalPromptLength?: number } | null;
  deepLinkRejected?: { reason: string; message: string } | null;
};
const fixture: { imports: WorkspaceOpenProjectRequest[]; deletions: typeof deletions; moves: typeof moves; pick: { status: string; path: string | null };
  picks: { title: string | null; initialDirectory: string | null }[];
  deepLinkResolutions: { requestId: string | null; approve: boolean }[];
  resolveDeepLinkFolder?: (request: { requestId: string | null; approve: boolean }) => Promise<{ status: string; message: string | null }>;
  /** What the page asked of the shell, in order, and the notice the test sends as the host does. */
  shell: string[]; notify: (notice: ShellNotice) => void } = { imports, deletions, moves, pick: { status: "unavailable", path: null }, picks: [], deepLinkResolutions: [], shell: [], notify: () => { } };
Object.assign(window, { projectFocusFixture: fixture });
// A shell where the application can keep running without its window, and nothing is remembered yet.
const closing = { onClose: "ask", deepLinks: true };
const preferences = () => ({ status: "ok", deepLinksBlockedByPolicy: localStorage.getItem("testBlockLinks") === "true", onClose: closing.onClose, canKeepRunning: true, platform: "windows", entryAdded: false, deepLinks: closing.deepLinks });
export const desktopShell = {
  ...demoShell,
  preferences: async () => preferences(),
  setOnClose: async (request: { onClose: string | null }) => {
    fixture.shell.push("setOnClose:" + request.onClose);
    closing.onClose = request.onClose ?? closing.onClose;
    return preferences();
  },
  setDeepLinks: async (request: { enabled: boolean }) => {
    fixture.shell.push("setDeepLinks:" + request.enabled);
    closing.deepLinks = request.enabled;
    return preferences();
  },
  resolveDeepLinkFolder: async (request: { requestId: string | null; approve: boolean }) => {
    fixture.deepLinkResolutions.push(request);
    if (fixture.resolveDeepLinkFolder) return await fixture.resolveDeepLinkFolder(request);
    return { status: request.approve ? "ok" : "canceled", message: null };
  },
  hide: async () => { fixture.shell.push("hide"); return { status: "ok" }; },
  exit: async () => { fixture.shell.push("exit"); return { status: "ok" }; },
  watch: async (_request: object, options?: { signal?: AbortSignal }) => {
    const waiting: ShellNotice[] = [];
    const coldStart = localStorage.getItem("testColdStart");
    if (coldStart) {
      localStorage.removeItem("testColdStart");
      waiting.push(JSON.parse(coldStart));
    }
    let wake = () => { };
    fixture.notify = notice => { waiting.push(notice); wake(); };
    options?.signal?.addEventListener("abort", () => wake(), { once: true });
    return (async function* () {
      while (!options?.signal?.aborted) {
        if (waiting.length === 0) await new Promise<void>(resolve => { wake = resolve; });
        while (waiting.length > 0) yield waiting.shift()!;
      }
    })();
  },
  pickFolder: async (request: { title: string | null; initialDirectory: string | null }) => { fixture.picks.push(request); return fixture.pick; },
};
export const workspace = {
  ...fixtureWorkspace,
  deleteProject: (request: WorkspaceDeleteProjectRequest) => new Promise<WorkspaceDeleteProjectResponse>(resolve => deletions.push({ request, resolve })),
  moveSession: (request: WorkspaceMoveSessionRequest) => new Promise<WorkspaceMoveSessionResponse>(resolve => moves.push({ request, resolve })),
  snapshot: async (): Promise<WorkspaceSnapshot> => {
    const snapshot = await fixtureWorkspace.snapshot() as WorkspaceSnapshot;
    const sessions = localStorage.getItem("archivedInfoFixture") === "true" ? [...snapshot.sessions,
      { ...snapshot.sessions[0], id: "recorded-info", title: "Closed transcript", fullTitle: "Closed transcript", archived: true, archivedAt: "2026-10-16T00:00:00Z" }]
      : snapshot.sessions;
    return { ...snapshot, projects: [...snapshot.projects, ...imported], sessions };
  },
  completeDirectory: async (request: WorkspaceDirectoryCompletionRequest): Promise<WorkspaceDirectoryCompletionResponse> => ({
    status: "complete", hostEpoch: request.expectedHostEpoch, directoryPath: request.directoryPath, prefix: request.prefix,
    directories: [], entriesVisited: 0, omittedUnsafeEntries: false,
  }),
  openProject: async (request: WorkspaceOpenProjectRequest): Promise<WorkspaceOpenProjectResponse> => {
    imports.push(request);
    if (request.confirmed) imported.push({ id: "imported", name: "Imported project", path: request.directoryPath, archived: false });
    return { status: request.confirmed ? "ok" : "confirmation_required", hostEpoch: request.expectedHostEpoch,
      requestedPath: request.directoryPath, projectPath: request.directoryPath, projectId: request.confirmed ? "imported" : null };
  },
};
