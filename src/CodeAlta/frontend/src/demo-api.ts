/* Local Vite-only demo backend. The packaged desktop always resolves #neoastra to the generated bridge. */
import type {
  AdaptiveSetting,
  BootStatus,
  ColorSchemeColors,
  ColorSchemeDocument,
  ColorSchemeSaveRequest,
  ConfigurationSnapshot,
  GlobalConfigModelTiersRequest, GlobalConfigModelTiersResponse, GlobalConfigSaveAdaptiveRequest, GlobalConfigSaveModelTiersRequest,
  HistoryRequest,
  HistoryResponse,
  SessionClaudeCodeRequest,
  WorkspaceClaudeCodeSessionRequest, WorkspaceClaudeCodeSessionPreviewRequest,
  WorkspaceClaudeCodeConversationsRequest,
  WorkspaceClaudeCodeSessionsRequest,
  WorkspaceForkSessionRequest,
  WorkspaceImportClaudeCodeSessionRequest,
  WorkspaceRewindSessionRequest,
  WorkspaceSessionTurnsRequest,
  WorkspaceSnapshot,
} from "../../obj/neoastra/neoastra";

export type * from "../../obj/neoastra/neoastra";

const snapshot: WorkspaceSnapshot = {
  configured: true,
  displayTextTruncated: false,
  projectsTruncated: false,
  sessionsTruncated: false,
  projects: [
    { id: "codealta", name: "CodeAlta", path: "C:\\code\\CodeAlta", archived: false },
    { id: "docs", name: "Documentation", path: "C:\\work\\docs", archived: false },
  ],
  sessions: [
    { messageCount: null, automationId: null, worktreePath: null, worktreeRoot: null, worktreeName: null, worktreeMissing: false, forkedFromSessionId: null, forkedFromTitle: null, forkKind: null, forkTurnCount: 0, rewindCount: 0, archived: false, archivedAt: null, spaceId: null, createdAt: null, id: "demo-active", title: "Build the desktop workspace", fullTitle: "Build the desktop workspace", fullTitleTruncated: false, parentSessionId: null, scopeKind: "project", projectId: "codealta", lineageIssue: null, workspacePath: "C:\\code\\CodeAlta", providerKey: "openai", updatedAt: "A few seconds ago" },
    { messageCount: null, automationId: null, worktreePath: null, worktreeRoot: null, worktreeName: null, worktreeMissing: false, forkedFromSessionId: null, forkedFromTitle: null, forkKind: null, forkTurnCount: 0, rewindCount: 0, archived: false, archivedAt: null, spaceId: null, createdAt: null, id: "demo-review", title: "Review runtime ownership", fullTitle: "Review runtime ownership", fullTitleTruncated: false, parentSessionId: null, scopeKind: "project", projectId: "codealta", lineageIssue: null, workspacePath: "C:\\code\\CodeAlta", providerKey: "openai", updatedAt: "18 minutes ago" },
    { messageCount: null, automationId: null, worktreePath: null, worktreeRoot: null, worktreeName: null, worktreeMissing: false, forkedFromSessionId: null, forkedFromTitle: null, forkKind: null, forkTurnCount: 0, rewindCount: 0, archived: false, archivedAt: null, spaceId: null, createdAt: null, id: "demo-docs", title: "Improve onboarding", fullTitle: "Improve onboarding", fullTitleTruncated: false, parentSessionId: null, scopeKind: "project", projectId: "docs", lineageIssue: null, workspacePath: "C:\\work\\docs", providerKey: "anthropic", updatedAt: "Yesterday" },
    { messageCount: null, automationId: null, worktreePath: null, worktreeRoot: null, worktreeName: null, worktreeMissing: false, forkedFromSessionId: null, forkedFromTitle: null, forkKind: null, forkTurnCount: 0, rewindCount: 0, archived: false, archivedAt: null, spaceId: null, createdAt: null, id: "demo-global", title: "Explore CodeAlta", fullTitle: "Explore CodeAlta", fullTitleTruncated: false, parentSessionId: null, scopeKind: "global", projectId: null, lineageIssue: null, workspacePath: null, providerKey: null, updatedAt: "Last week" },
  ],
};

const historyEntries: HistoryResponse["entries"] = [
  {
    tool: null, files: null, images: null, activityId: null, bodyOmitted: false, contentId: "user-1", eventType: "contentCompleted", kind: "User",
    details: null, detailsTruncated: false, interactionId: null, sourceSessionId: null, prompt: null, name: null, offset: "0", parentActivityId: null, phase: null, providerId: "demo", runId: "demo-run",
    sessionId: "demo-active", text: "Create a usable desktop workspace I can run locally.", textTruncated: false,
    timestamp: "2026-09-22T10:12:00Z",
  },
  {
    tool: null, files: null, images: null, activityId: null, bodyOmitted: false, contentId: "assistant-1", eventType: "contentCompleted", kind: "Assistant",
    details: null, detailsTruncated: false, interactionId: null, sourceSessionId: null, prompt: null, name: null, offset: "1", parentActivityId: null, phase: null, providerId: "demo", runId: "demo-run",
    sessionId: "demo-active", text: "The workspace shell is ready. Select sessions, inspect history, and try the composer below.", textTruncated: false,
    timestamp: "2026-09-22T10:12:04Z",
  },
];

const bootStatus: BootStatus = {
  commandReviewEnabled: false,
  hostAvailable: false,
  hostEpoch: null,
  ownedAsksEnabled: false,
  ownedUserInputEnabled: false,
  developerMode: false,
  configRecovery: false,
  providerSetup: false,
  closing: null,
  productName: "CodeAlta Desktop Demo",
  state: "demo",
  version: "local preview",
};

export const neoRpcContractHash = "demo";
export const boot = Object.freeze({ status: async () => bootStatus, appearance: async () => ({ status: "ok" }), report: async () => ({ status: "ok" }) });
export const configuration = Object.freeze({ snapshot: async (): Promise<ConfigurationSnapshot> => ({
  providerRuntimeAvailable: true,
  pluginRuntimeAvailable: true,
  providerBrands: [],
  providersTruncated: false,
  pluginsTruncated: false,
  providers: [
    { id: "openai", name: "OpenAI", type: "openai-responses", enabled: true, isDefault: true, defaultModel: "gpt-5", defaultReasoning: "High" },
    { id: "anthropic", name: "Anthropic", type: "anthropic", enabled: true, isDefault: false, defaultModel: "claude-sonnet-4-5", defaultReasoning: null },
  ],
  plugins: [
    { id: "sample.workspace", name: "Workspace insights", version: "0.1.0", state: "Active", contributionCount: 2 },
  ],
}) });
export const modelCatalog = Object.freeze({
  providers: async () => ({ status: "unconfigured", epoch: null, providers: [], truncated: false }),
  probe: async () => ({ status: "unconfigured", epoch: null, providerId: null, availability: "Unknown" }),
  revalidate: async () => ({ status: "unconfigured", epoch: null, providerId: null, availability: "Unknown", current: false }),
  models: async () => ({ status: "unconfigured", epoch: null, providerId: null, availability: "Unknown", models: [], truncated: false }),
});
export const workspace = Object.freeze({
  snapshot: async () => snapshot,
  // The demo has no journal to list the turns of, to fork or to rewind.
  sessionTurns: async (request: WorkspaceSessionTurnsRequest) => ({ status: "unconfigured", hostEpoch: null, sessionId: request.sessionId, turns: [], total: 0, activeRunId: null, revision: null }),
  forkSession: async (request: WorkspaceForkSessionRequest) => ({ status: "unconfigured", hostEpoch: null, scope: null, projectId: null, projectPath: null, sessionId: request.sessionId,
    forkSessionId: null, title: null, turnCount: 0, prompt: null, promptTruncated: false }),
  // Nor any Claude Code session started elsewhere to list or import.
  claudeCodeSessions: async (request: WorkspaceClaudeCodeSessionsRequest) => ({ status: "no_provider", hostEpoch: null, projectId: request.projectId,
    projectPath: request.projectPath, providerId: null, offset: request.offset, sessions: [], total: 0 }),
  claudeCodeConversations: async (_request: WorkspaceClaudeCodeConversationsRequest) => ({ status: "no_provider", hostEpoch: null, providerId: null, conversations: [], total: 0 }),
  importClaudeCodeSession: async (request: WorkspaceImportClaudeCodeSessionRequest) => ({ status: "unconfigured", hostEpoch: null, projectId: request.projectId,
    projectPath: request.projectPath, cliSessionId: request.cliSessionId, sessionId: null }),
  claudeCodeSessionConversation: async (request: WorkspaceClaudeCodeSessionRequest) => ({ status: "unconfigured", hostEpoch: null, projectId: request.projectId,
    projectPath: request.projectPath, cliSessionId: request.cliSessionId, resumeCommand: null, workingDirectory: null, held: null,
    configDir: null, windows: false, home: null }),
  openClaudeCodeSessionInVsCode: async (request: WorkspaceClaudeCodeSessionRequest) => ({ status: "unconfigured", hostEpoch: null, projectId: request.projectId,
    projectPath: request.projectPath, cliSessionId: request.cliSessionId }),
  claudeCodeSessionPreview: async (request: WorkspaceClaudeCodeSessionPreviewRequest) => ({ status: "unconfigured", hostEpoch: null, projectId: request.projectId,
    projectPath: request.projectPath, cliSessionId: request.cliSessionId, sessionId: null, title: null, page: { status: "unconfigured", entries: [], next: null, tailOmitted: false } }),
  rewindSession: async (request: WorkspaceRewindSessionRequest) => ({ status: "unconfigured", hostEpoch: null, scope: null, projectId: null, projectPath: null, sessionId: request.sessionId,
    turnCount: 0, removedTurnCount: 0, prompt: null, promptTruncated: false, removedTurnsSessionId: null, removedTurnsTitle: null, rewindCount: 0, spaceId: null }),
  history: async (request: HistoryRequest): Promise<HistoryResponse> => ({
    entries: historyEntries.map(entry => ({ ...entry, sessionId: request.sessionId })),
    next: null,
    status: "ok",
    tailOmitted: false,
  }),
});

const unavailable = async () => { throw new Error("This operation requires the packaged desktop host."); };
function unavailableService<Method extends string>(...methods: Method[]) {
  return Object.freeze(Object.fromEntries(methods.map(method => [method, unavailable])) as Record<Method, typeof unavailable>);
}
const emptyPage = async () => ({ status: "ok", rows: [], next: null, epoch: "demo" });

export const sessionDisplay = unavailableService("observe");
export const sessionRuntimeState = unavailableService("current");
export const sessionRetentionProtection = Object.freeze({ publish: async () => ({ accepted: true, reason: null }) });
export const sessionUsage = unavailableService("read");
export const sessionPermissions = Object.freeze({ list: emptyPage, resolve: unavailable, skillContent: unavailable });
export const conversationHeld = Object.freeze({ list: async () => ({ status: "ok", hostEpoch: "demo", sessionId: null, entries: [] }), resolve: unavailable });
// The demo has no Claude Code conversation to open in VS Code or a terminal.
const noClaudeCodeConversation = async (request: SessionClaudeCodeRequest) => ({ status: "unconfigured", epoch: null, sessionId: request.sessionId,
  cliSessionId: null, resumeCommand: null, workingDirectory: null, held: null, configDir: null, windows: false, home: null });
export const sessionOperations = Object.freeze({
  abort: unavailable, abortRun: unavailable, stopSubAgents: unavailable, compact: unavailable,
  receipts: emptyPage, send: unavailable, steer: unavailable,
  // The demo has no session whose changes are reviewed before commit.
  reviewBeforeCommit: unavailable, setReviewBeforeCommit: unavailable,
  // Nor options of a session: the defaults.
  options: unavailable, setOptions: unavailable,
  claudeCodeConversation: noClaudeCodeConversation, releaseClaudeCodeConversation: noClaudeCodeConversation,
  openInVsCode: async (request: SessionClaudeCodeRequest) => ({ status: "unconfigured", epoch: null, sessionId: request.sessionId }),
});
export const sessionAsks = Object.freeze({ answer: unavailable, cancel: unavailable, list: emptyPage, observe: unavailable });
export const sessionNotes = unavailableService("current");
export const sideQuestion = unavailableService("ask", "threads");
export const shellCommands = unavailableService("run");
export const releaseNotes = unavailableService("list", "read", "picture");
export const sessionPluginEvents = unavailableService("read");
// The demo has no host process: nothing to repair, nothing to keep running.
export const startupConfig = unavailableService("read", "reload", "validate", "save", "leave");
export const appUpdate = Object.freeze({
  check: async () => ({ status: "unavailable", packageId: "CodeAlta", currentVersion: "demo", latestVersion: null, command: null, releaseNotes: null, canInstall: false, installed: null }),
  openReleaseNotes: async () => ({ status: "unavailable" }), install: async () => ({ status: "unavailable" }), restart: async () => ({ status: "unavailable" }), cancelInstallation: async () => ({ status: "unavailable" }),
  watch: async () => (async function* () { })(),
  runtimeStatus: async () => ({ status: "current", version: "demo", minimumVersion: "demo", fullVersion: null, directory: null, dotnetRoot: null, executable: null }), openRuntimeDownload: async () => ({ status: "unavailable" }),
});
export const desktopShell = Object.freeze({
  preferences: async () => ({ status: "unavailable", onClose: "ask", canKeepRunning: false, platform: "windows", entryAdded: false }),
  setOnClose: async () => ({ status: "unavailable", onClose: "ask", canKeepRunning: false, platform: "windows", entryAdded: false }),
  setPromptPopupDelay: async () => ({ status: "unavailable", onClose: "ask", canKeepRunning: false, platform: "windows", entryAdded: false }),
  setDeepLinks: async () => ({ status: "unavailable", onClose: "ask", canKeepRunning: false, platform: "windows", entryAdded: false }),
  resolveDeepLinkFolder: async () => ({ status: "unavailable", message: null }),
  hide: async () => ({ status: "unavailable" }), exit: async () => ({ status: "unavailable" }), watch: unavailable,
  pickFolder: async () => ({ status: "unavailable", path: null }), revealEntry: async () => ({ status: "unavailable" }),
  pasteFiles: async () => ({ files: [], isImage: false }),
  readDroppedFile: async () => ({ status: "unavailable", name: null, mediaType: null, base64: null }),
});
export const providerLogin = unavailableService("status", "login", "logout");
export const providerUsage = unavailableService("read", "reportFavorites");
export const managedPolicy = unavailableService("read", "refresh");
export const projectFiles = unavailableService("read", "write", "list", "stat", "create", "rename", "delete", "image", "reveal", "openExternal", "search", "watch");
export const projectGit = unavailableService("status", "changes", "commits", "file", "watch", "overview", "history", "commit", "act", "commitChanges", "rebaseCommits", "rebaseInteractive");
export const worktrees = unavailableService("list", "create", "remove", "branches", "switch", "settings", "saveSettings", "inventory", "removeMany", "openEditor", "openExternal");
export const externalEditors = unavailableService("list", "set", "openFolder");
export const cloudSessions = unavailableService("readiness", "start", "startState", "cancelStart", "bringHere", "details", "send", "continueHere");
export const mcpHost = unavailableService("status", "setEnabled", "setTailnet");
export const network = unavailableService("read", "save", "check");
export const secrets = Object.freeze({ list: async () => ({ status: "unavailable", protection: null, secrets: [], variables: [] }),
  listEnvironment: async () => ({ status: "unavailable", projects: [], spaces: [] }),
  setSecret: async () => ({ status: "unavailable", message: null }), rotateSecret: async () => ({ status: "unavailable", message: null }),
  deleteSecret: async () => ({ status: "unavailable", message: null }), setVariable: async () => ({ status: "unavailable", message: null }),
  deleteVariable: async () => ({ status: "unavailable", message: null }), pending: async () => ({ status: "unavailable", pending: [], canConfirm: false, reason: null }) });
export const machines = Object.freeze({ list: async () => ({ status: "unavailable", hostEpoch: null, machines: [] }), refresh: async () => ({ status: "unavailable", hostEpoch: null, machines: [] }),
  previewPairing: unavailable, pair: unavailable, forget: unavailable, newSession: unavailable, newSessionChoices: unavailable, watch: async () => (async function* () { })(),
  moveSettings: unavailable, setReceiveMoves: unavailable, movePreview: unavailable, moveSession: unavailable,
  plugins: async () => ({ status: "unavailable", message: null, started: false, pluginsDirectory: null, plugins: [], problems: [] }),
  setPluginEnabled: unavailable, buildPlugin: unavailable, reloadPlugin: unavailable, refreshPlugins: unavailable });
export const modelServers = Object.freeze({ machines: async () => ({ status: "unavailable", machines: [] }), status: async () => ({ status: "unavailable", json: null, message: null }),
  act: async () => ({ status: "unavailable", json: null, message: null }), useInSessions: async () => ({ status: "unavailable", results: [] }),
  hubSearch: async () => ({ status: "unavailable", json: null, message: null }), hubModel: async () => ({ status: "unavailable", json: null, message: null }),
  watch: async () => (async function* () { })() });
export const fleetServer = Object.freeze({ status: async () => ({ status: "unavailable", servers: [], deviceId: null, words: null }),
  create: unavailable, join: unavailable, leave: unavailable, createToken: unavailable, devices: unavailable, approve: unavailable, revoke: unavailable,
  linkSpace: unavailable, directory: async () => ({ status: "unavailable", linkId: null, url: null, organization: null, connection: null, machines: [], sessions: [] }),
  telemetry: unavailable, setTelemetry: unavailable, updates: unavailable, startUpdate: unavailable, cancelUpdate: unavailable, setUpdatePolicy: unavailable,
  statistics: async () => ({ status: "unavailable", view: null, message: null }), watch: async () => (async function* () { })() });
// A browser preview neither measures nor edits the user's real profile.
export const storage = Object.freeze({
  readSettings: async () => ({ status: "unavailable", rootPath: null, settings: null, error: null }),
  saveSettings: async () => ({ status: "unavailable", rootPath: null, settings: null, error: null }),
  archivePolicies: async () => ({ status: "unavailable", policies: [] }),
  addArchivePolicy: async () => ({ status: "unavailable", policies: [] }),
  removeArchivePolicy: async () => ({ status: "unavailable", policies: [] }),
  scan: async () => (async function* () { yield { status: "unavailable", snapshot: null, processedFiles: "0", processedDirectories: "0" }; })(),
  watchMaintenance: unavailable,
  watchRetention: unavailable,
});
// A browser preview measures no disk and deletes nothing.
export const diskUsage = Object.freeze({
  last: async () => ({ status: "unavailable", measurement: null, running: false, current: false }),
  scan: async () => (async function* () { yield { status: "unavailable", kind: null, progress: null, project: null, profile: null, done: null, problem: null }; })(),
  clean: async () => (async function* () { yield { kind: "done", progress: null, result: { status: "unavailable", message: null, entries: [], bytesFreed: "0", moreRemain: false, checkout: null } }; })(),
});
// A browser preview has no microphone permission, no model and no worker: speech to prompt does not exist there.
const noSpeech = async () => ({ status: "unavailable", supported: false, enabled: false, model: "", modelId: null, models: [], rootPath: null, send: "manual", error: null });
export const speech = Object.freeze({
  read: noSpeech, saveSettings: noSpeech, delete: noSpeech,
  install: async () => ({ status: "unavailable" }), cancelInstall: async () => ({ status: "unavailable" }),
  watch: async () => (async function* (): AsyncGenerator<{ state: string; modelId: string | null; modelName: string | null; receivedBytes: string; totalBytes: string; error: string | null }> { })(),
  start: async () => ({ status: "unavailable", id: null }), append: async () => ({ status: "unavailable" }),
  listen: async () => (async function* (): AsyncGenerator<{ state: string; finalText: string; partialText: string; error: string | null }> { })(),
  stop: async () => ({ status: "unavailable", text: "", error: null }),
});
// A browser preview runs no model: no language of a secure project is offered there.
const noPseudonymizer = async () => ({ status: "unavailable", languages: [], download: null });
export const pseudonymizer = Object.freeze({ models: noPseudonymizer, install: noPseudonymizer, delete: noPseudonymizer });
// A browser preview downloads nothing: the Claude Code CLI is not known there.
export const claudeCli = Object.freeze({
  read: async () => ({ status: "unavailable", supported: false, version: "", size: "0", pinnedPath: null, installedPath: null, installedVersion: null, windows: false, home: null }),
  check: async () => ({ status: "unavailable", providerKey: null, claude: false, executable: null, configDir: null, supported: false, version: "", size: "0", windows: false, home: null }),
  install: async () => ({ status: "unavailable" }), cancelInstall: async () => ({ status: "unavailable" }),
  watch: async () => (async function* (): AsyncGenerator<{ state: string; receivedBytes: string; totalBytes: string; error: string | null }> { })(),
});
// A browser preview runs no command, so it has no sandbox.
const noSandboxSession = async () => ({ status: "unavailable", own: null, profile: null, source: "none", problem: null, choices: [] });
export const sandboxSettings = Object.freeze({
  read: async () => ({ status: "unavailable", availability: null, allSessions: null, profiles: [], scopes: [] }),
  saveAllSessions: unavailable, saveProfile: unavailable, deleteProfile: unavailable, setScope: unavailable,
  session: noSandboxSession, setSession: noSandboxSession, draft: noSandboxSession,
  check: async () => (async function* (): AsyncGenerator<{ status: string; id: string | null; passed: boolean | null; detail: string | null }> { })(),
});
// A browser preview has no built-in browser of its own: it says so, and the browser tab shows why.
const noBrowser = async () => ({ status: "unsupported", session: null, pageId: null });
export const browser = Object.freeze({ state: noBrowser, open: noBrowser, close: noBrowser, select: noBrowser, move: noBrowser, navigate: noBrowser, answerDialog: noBrowser,
  command: noBrowser, place: noBrowser, capture: async () => ({ status: "unavailable", image: null, width: 0, height: 0 }) });
export const terminals = unavailableService("acknowledge", "attach", "close", "create", "detach", "input", "open", "profiles", "rename", "resize", "show", "watch");
// The demo starts no session by itself: its automations tab says so.
const noAutomations = async () => ({ status: "unavailable", paused: false, scanned: false, items: [], faults: [], runs: [], upcoming: [] });
export const automations = Object.freeze({ list: noAutomations, refresh: noAutomations, save: unavailable, delete: unavailable, setEnabled: unavailable,
  allow: unavailable, setPaused: unavailable, run: unavailable, runs: unavailable, preview: unavailable, watch: unavailable });
// The demo has no library of scripts and runs none.
export const workflows = Object.freeze({ scripts: async () => ({ status: "unavailable", scripts: [] }), runs: async () => ({ status: "unavailable", runs: [] }),
  run: unavailable, saveAsScript: unavailable, resume: unavailable, stop: unavailable, source: async () => ({ status: "unavailable", source: null }), runDetail: async () => ({ status: "unavailable", run: null, records: [], source: null, result: null, mermaid: null }) });
// The demo has no project folder to keep tasks and plans in.
export const workItems = Object.freeze({ list: async () => ({ status: "unavailable", projects: [], settings: null, plansFolders: [] }), read: unavailable, act: unavailable,
  saveSettings: unavailable, projectSettings: unavailable, saveProjectSettings: unavailable, watch: unavailable });
// The demo has no checkout whose plans and changes the user reviews.
export const reviews = Object.freeze({ list: async () => ({ status: "unavailable", threads: [], rounds: [], viewed: [], request: null, readOnly: null, message: null }),
  add: unavailable, update: unavailable, delete: unavailable, resolve: unavailable, resolveAddressed: unavailable, reply: unavailable, viewed: unavailable,
  submit: unavailable, counts: async () => ({ status: "unavailable", checkouts: [] }), overview: async () => ({ status: "unavailable", projects: [] }),
  forgetCheckout: unavailable, deleteReview: unavailable, watch: unavailable });
// The demo has no host that keeps bookmarks.
export const bookmarks = Object.freeze({ list: async () => ({ status: "unavailable", bookmarks: [], truncated: false }), add: unavailable, rename: unavailable, remove: unavailable,
  resolve: unavailable, watch: unavailable });
// The demo has no index of sessions to search.
export const localSearch = Object.freeze({ query: async () => ({ status: "unavailable", hits: [], truncated: false, meaning: "off", milliseconds: 0 }),
  locate: unavailable, status: unavailable, overview: unavailable, browse: unavailable, activity: unavailable, saveSettings: unavailable, setExcluded: unavailable, reindex: unavailable,
  registerCommands: async () => ({ status: "unavailable" }), watch: unavailable, turnOnMeaning: unavailable, turnOffMeaning: unavailable, pauseMeaning: unavailable,
  cancelDownload: unavailable, deleteModel: unavailable, answerOffer: unavailable });
// The demo has no repository whose issues could be read.
export const issues = Object.freeze({ sources: async () => ({ status: "unavailable", sources: [] }), list: unavailable, read: unavailable, start: unavailable, openLink: unavailable });
export const markdownLinks = Object.freeze({ open: async () => ({ status: "unavailable", hostEpoch: "" }),
  image: async () => ({ status: "unavailable", hostEpoch: "", mediaType: null, base64: null, fullPath: null }), reveal: async () => ({ status: "unavailable", hostEpoch: "" }),
  path: async () => ({ status: "unavailable", hostEpoch: "", fullPath: null }), openExternal: async () => ({ status: "unavailable", hostEpoch: "" }),
  chartData: async () => ({ status: "unavailable", hostEpoch: "", text: null }) });
// The demo has no host to keep the instructions for a pull request.
// The identity of a space needs a host that keeps spaces.
export const spaceIdentity = Object.freeze({ get: async () => ({ status: "unavailable", message: null, identity: null, usual: null }),
  update: async () => ({ status: "unavailable", message: null, identity: null, usual: null }), check: async () => ({ status: "unavailable", lines: [] }),
  session: async () => ({ status: "unavailable", spaceId: null, gitAuthor: null, signing: null, signOff: false, gitHubProfile: null, jiraSite: null, jiraEmail: null, cli: [], projectEnvironmentNames: [] }) });
export const spaceLinks = Object.freeze({ get: async () => ({ status: "unavailable", message: null, links: null, browsers: [] }),
  update: async () => ({ status: "unavailable", message: null, links: null, browsers: [] }) });
// The spaces need a host that keeps them: the demo has the default one alone.
export const spaces = Object.freeze({ list: async () => ({ status: "unavailable", spaces: [] }), activity: async () => ({ status: "unavailable", sessions: [], truncated: false }),
  create: unavailable, update: unavailable, delete: unavailable, assign: unavailable, reorder: unavailable, shown: unavailable,
  watch: unavailable, assignments: async () => ({ status: "unavailable", providers: [], mcpServers: [], plugins: [], skills: [], prompts: [] }),
  assignResource: unavailable, setAgentPrompt: unavailable, setDisabledTools: unavailable,
  sessionResources: async () => ({ status: "unavailable", spaceId: null, mcpServers: [], skills: [], prompts: [], plugins: [] }) });
// The labels of the projects need a host that keeps them: the demo has none.
export const labels = Object.freeze({ list: async () => ({ status: "unavailable", labels: [] }),
  create: unavailable, update: unavailable, move: unavailable, delete: unavailable, assign: unavailable });
// The sub-projects of a monorepo need a host that keeps the projects: the demo has none.
export const subProjects = Object.freeze({ map: async () => ({ status: "unavailable", map: null }),
  inspect: async () => ({ status: "unavailable", declared: 0, optional: 0, monorepo: false, claimedBy: null, workspaces: [] }),
  scan: async () => ({ status: "unavailable", candidates: [], truncated: false, message: null }),
  show: unavailable, add: unavailable, update: unavailable, remove: unavailable, label: unavailable });
// The browser demo is a single window: the page is the main window, and no other can be opened.
export const windows = Object.freeze({ current: async () => ({ status: "unavailable", window: null, pageState: null, restoreAtStartup: true, canDrag: false, windows: [] }),
  list: async () => ({ status: "unavailable", windows: [], restoreAtStartup: true }), watch: unavailable, report: async () => ({ status: "unavailable" }), moveTab: unavailable, refuseMove: unavailable,
  focusTab: unavailable, focus: unavailable, close: unavailable, open: unavailable, setIdentity: unavailable, forget: unavailable, setRestoreAtStartup: unavailable,
  displays: async () => ({ status: "unavailable", displays: [] }), dragOver: unavailable, drop: unavailable });
export const pullRequestPrompts = Object.freeze({ list: async () => ({ status: "unavailable", items: [] }), save: unavailable, delete: unavailable });
export const startPrompts = Object.freeze({ list: async () => ({ status: "unavailable", items: [] }), save: unavailable, delete: unavailable });
export const promptImages = unavailableService("read", "list", "revealFile");
export const toolCalls = unavailableService("read", "readJob", "observe", "readMessage");
// A browser preview runs no MCP server: no tool call has a view to open.
export const mcpApps = unavailableService("open", "callTool", "readResource", "close");
// A browser preview has no host that serves the page of an artifact in a frame of its own.
export const artifacts = unavailableService("open", "reload", "close", "stamp", "watch", "trust", "revoke", "browse", "context", "formats", "export", "push", "revisions", "exportDecide", "saveTweaks", "comments", "comment", "reply", "editComment", "deleteComment", "resolve", "sendReview", "fontCatalog", "fontPreview", "installFont");
// The demo keeps the user's color schemes in the browser, where the desktop keeps a file for each.
const demoSchemesKey = "codealta.demo.colorSchemes.v1";
const noColors: ColorSchemeColors = { background: null, text: null, muted: null, accent: null, success: null, warning: null, danger: null };
function demoSchemes(): ColorSchemeDocument[] {
  try { const value: unknown = JSON.parse(localStorage.getItem(demoSchemesKey) ?? "[]"); return Array.isArray(value) ? value : []; } catch { return []; }
}
function keepDemoSchemes(schemes: readonly ColorSchemeDocument[]): boolean {
  try { localStorage.setItem(demoSchemesKey, JSON.stringify(schemes)); return true; } catch { return false; }
}
export const colorSchemes = Object.freeze({
  list: async () => ({ status: "ok", directory: null, schemes: demoSchemes(), problems: [] }),
  save: async (request: ColorSchemeSaveRequest) => {
    const schemes = demoSchemes(), name = (request.name ?? "").trim();
    if (name === "") return { status: "invalid", id: null, message: "A color scheme needs a name." };
    let id = request.id;
    if (!id) {
      const stem = name.toLowerCase().replace(/[^a-z0-9]+/g, "-").replace(/^-+|-+$/g, "") || "scheme";
      id = stem;
      for (let number = 2; schemes.some(scheme => scheme.id === id); number++) id = `${stem}-${number}`;
    }
    const scheme = { id, name, base: request.base ?? "blueprint", light: request.light ?? noColors, dark: request.dark ?? noColors, darker: request.darker ?? noColors };
    return keepDemoSchemes([...schemes.filter(other => other.id !== id), scheme].sort((left, right) => left.id.localeCompare(right.id)))
      ? { status: "ok", id, message: null } : { status: "write_failed", id: null, message: null };
  },
  delete: async (request: { id: string | null }) => {
    const schemes = demoSchemes();
    if (!schemes.some(scheme => scheme.id === request.id)) return { status: "not_found", message: null };
    return { status: keepDemoSchemes(schemes.filter(scheme => scheme.id !== request.id)) ? "ok" : "write_failed", message: null };
  },
  reveal: async () => ({ status: "unavailable", message: null }),
});
// The demo has no host process to log anything.
export const applicationLogs = Object.freeze({
  errors: async () => ({ unseen: false }), seen: async () => ({ unseen: false }),
  read: async () => ({ status: "unavailable", rows: [], captureOmitted: "0", readOmitted: 0, captureId: null, boundary: "0", grant: "" }),
  clear: async () => ({ status: "unavailable", captureId: null, clearedRows: 0, coveredOmitted: "0", boundary: "0" }),
  levels: async () => ({ status: "unavailable", level: "info", features: [], levels: [], editable: false }),
  saveLevels: async () => ({ status: "unavailable", level: "info", features: [], levels: [], editable: false }),
});
export const composerStatus = unavailableService("read", "readMcp");
export const pluginUi = Object.freeze({ contributions: unavailable, buttons: async () => ({ status: "unavailable", place: null, buttons: [] }), regions: unavailable, invokeCommand: unavailable, searchPicker: unavailable, watch: unavailable, respond: unavailable, dialogAction: unavailable });
// The canvases are tabs of plugins, which a browser without the host does not run.
export const canvases = Object.freeze({ list: async () => ({ status: "unavailable", canvases: [] }), open: unavailable, visible: unavailable, close: unavailable, closeSpace: unavailable,
  action: unavailable, describe: unavailable, watch: unavailable });
// The user guide ships beside the application: a browser without the host has none to show.
export const documentation = Object.freeze({ menu: async () => ({ status: "unavailable", home: null, items: [], pages: [], canAsk: false }), page: unavailable, image: unavailable,
  search: unavailable, ask: unavailable, watch: unavailable });
export const sessionUserInput = Object.freeze({ cancel: unavailable, list: emptyPage, resolve: unavailable });
// The settings of the host: a browser without the host has the built-in ones of the page alone, read only where the page keeps them.
export const settings = Object.freeze({ otherTools: async () => ({ status: "unavailable", folders: [] }), catalog: async () => ({ status: "unavailable", settings: [] }), get: async () => ({ status: "unavailable", value: null, source: null, message: null, choices: null }),
  set: async () => ({ status: "unavailable", value: null, previous: null, message: null }), reportWindow: async () => ({ status: "unavailable" }), told: async () => ({ status: "unavailable" }), watch: unavailable });

const demoAttribution = Object.freeze({ status: "unavailable", coAuthor: true, coAuthorTrailer: "", defaultCoAuthorTrailer: "", externalWriting: true,
  externalWritingInstruction: "", defaultExternalWritingInstruction: "", message: null });

// The demo keeps the model tiers in memory, as a host where none is set yet: Settings > Models, the page of a space and
// the composers read them, and what they save is kept until the page loads again.
type DemoFallback = GlobalConfigSaveModelTiersRequest["fallback"];
// The fallback of a space is null while it follows the global one.
type DemoTiers = Readonly<{ tiers: GlobalConfigSaveModelTiersRequest["tiers"]; fallback: DemoFallback | null }>;
let demoGlobalTiers: Readonly<{ tiers: GlobalConfigSaveModelTiersRequest["tiers"]; fallback: DemoFallback }> = {
  tiers: ["complex", "standard", "quick"].map(tier => ({ tier, builtIn: true, label: null, description: null, targets: [], choice: null })),
  fallback: { enabled: false, onQuota: true, onUnavailable: true, resume: false, maxResumes: 5 } };
const demoSpaceTiers = new Map<string, DemoTiers>();
let demoAdaptive: AdaptiveSetting | null = null;
const demoSpaceAdaptive = new Map<string, AdaptiveSetting>();
// The tiers of a space are its own once it saved some, the global ones otherwise. The demo does not know the space of a
// session: a session reads the global ones. Adaptive is ready once it has a level, whatever its providers.
function demoTierReply(spaceId: string | null): GlobalConfigModelTiersResponse {
  const own = spaceId ? demoSpaceTiers.get(spaceId) : undefined;
  const custom = spaceId ? demoSpaceAdaptive.get(spaceId) : undefined;
  const adaptive = custom ?? demoAdaptive;
  return { status: "ok", message: null, source: own ? "space" : "global", spaceId, pending: false,
    tiers: (own ?? demoGlobalTiers).tiers, fallback: own?.fallback ?? demoGlobalTiers.fallback,
    adaptiveSource: custom ? "space" : "global", adaptive, adaptiveReady: (adaptive?.levels.length ?? 0) > 0, adaptiveProposal: null };
}

// The demo has no host configuration file: the editor reports itself unavailable.
export const globalConfig = Object.freeze({
  modelTiers: async (request: GlobalConfigModelTiersRequest) => demoTierReply(request.spaceId),
  saveModelTiers: async (request: GlobalConfigSaveModelTiersRequest) => {
    if (!request.spaceId) demoGlobalTiers = { tiers: request.tiers, fallback: request.fallback };
    else if (request.useGlobal) demoSpaceTiers.delete(request.spaceId);
    else {
      // As the host: the fallback of a space stays the global one until it is saved different from it.
      const own = demoSpaceTiers.get(request.spaceId)?.fallback != null || JSON.stringify(request.fallback) !== JSON.stringify(demoGlobalTiers.fallback);
      demoSpaceTiers.set(request.spaceId, { tiers: request.tiers, fallback: own ? request.fallback : null });
    }
    return demoTierReply(request.spaceId);
  },
  saveAdaptive: async (request: GlobalConfigSaveAdaptiveRequest) => {
    if (!request.spaceId) demoAdaptive = request.adaptive;
    else if (request.adaptive) demoSpaceAdaptive.set(request.spaceId, request.adaptive);
    else demoSpaceAdaptive.delete(request.spaceId);
    return demoTierReply(request.spaceId);
  },
  read: async () => ({ status: "unavailable", content: null, revision: null }),
  reviewSettings: async () => ({ status: "unavailable", beforeCommit: false }),
  saveReviewSettings: async () => ({ status: "unavailable", beforeCommit: false }),
  attributionSettings: async () => demoAttribution,
  saveAttributionSettings: async () => demoAttribution,
  spaceAttribution: async () => ({ status: "unavailable", message: null, global: null, custom: null }),
  saveSpaceAttribution: async () => ({ status: "unavailable", message: null, global: null, custom: null }),
  promptSuggestionSettings: async () => ({ status: "unavailable", enabled: true }),
  savePromptSuggestionSettings: async () => ({ status: "unavailable", enabled: true }),
  codeModeSettings: async () => ({ status: "unavailable", mode: null, modes: [], scopes: [] }),
  saveCodeModeSettings: async () => ({ status: "unavailable", mode: null, modes: [], scopes: [] }),
  codeModeProvider: async () => ({ status: "unavailable", provider: null, allSessions: null, models: [] }),
  saveCodeModeScope: async () => ({ status: "unavailable", message: null }),
  validate: async () => ({ valid: true, message: null, line: null, column: null }),
  save: async () => ({ status: "unavailable", revision: null, message: null, line: null, column: null, providersApplied: 0 }),
  providers: async () => ({ status: "unavailable", revision: null, defaultProvider: null, providers: [], providerTypes: [], reasoningEfforts: [], typeDefaults: [], builtIn: [] }),
  saveProvider: async () => ({ status: "unavailable", revision: null, message: null, line: null, column: null, providersApplied: 0 }),
  keepKeyAsSecret: async () => ({ status: "unavailable", revision: null, message: null, line: null, column: null, providersApplied: 0 }),
  setCodexUsageProvider: async () => ({ status: "unavailable", revision: null, message: null, line: null, column: null, providersApplied: 0 }),
  deleteProvider: async () => ({ status: "unavailable", revision: null, message: null, line: null, column: null, providersApplied: 0 }),
  addBuiltInProvider: async () => ({ status: "unavailable", revision: null, message: null, line: null, column: null, providersApplied: 0 }),
  sessionTitles: async () => ({ status: "unavailable", mode: null }),
  saveSessionTitles: async () => ({ status: "unavailable", mode: null }),
  disabledTools: async () => ({ status: "unavailable", tools: [], known: [] }),
  saveDisabledTools: async () => ({ status: "unavailable", tools: [], known: [] }),
  pluginProviderDetails: async () => ({ status: "unavailable", summary: null, detail: null, update: null, signInMethods: [] }),
  updatePluginProvider: unavailable,
});

// The demo has no host to edit: every Settings editor reports itself unavailable.
export const mcpServers = Object.freeze({
  list: async () => ({
    status: "unavailable", projectId: null, servers: [], globalConfigState: null, projectConfigState: null,
    mcpEnabled: false, policyReadError: false, omitted: 0, unsupported: [],
  }),
  save: async () => ({ status: "unavailable", message: null }),
  remove: async () => ({ status: "unavailable", message: null }),
  setEnabled: async () => ({ status: "unavailable", message: null }),
  setToolEnabled: async () => ({ status: "unavailable", message: null }),
  test: async () => ({ status: "unavailable", tools: 0, detail: null }),
  login: unavailable,
  logout: async () => ({ status: "unavailable", removed: false }),
});
export const agentPrompts = Object.freeze({
  list: async () => ({ status: "unavailable", projectId: null, prompts: [], omitted: 0 }),
  read: async () => ({ status: "unavailable", prompt: null, message: null }),
  save: async () => ({ status: "unavailable", revision: null, message: null }),
  delete: async () => ({ status: "unavailable", revision: null, message: null }),
  compose: async () => ({ status: "unavailable", parts: [], missing: [], circular: [], systemPromptId: null, disabledTools: [], body: "", tokens: 0, truncated: false }),
});
export const skills = Object.freeze({
  list: async () => ({ status: "unavailable", projectId: null, skills: [], omitted: 0 }),
  offered: async () => ({ status: "unavailable", skills: [] }),
  mentions: async () => ({ mentions: [] }),
  canBegin: async () => ({ allowed: true }),
  setEnabled: async () => ({ status: "unavailable", changed: 0, message: null }),
  setAllEnabled: async () => ({ status: "unavailable", changed: 0, message: null }),
  setMatchingEnabled: async () => ({ status: "unavailable", changed: 0, message: null }),
  detail: unavailable,
  create: async () => ({ status: "unavailable", name: null, message: null }),
  delete: async () => ({ status: "unavailable", changed: 0, message: null }),
  // The demo has no MCP server: none of its skills is listed.
  listMcp: async () => ({ status: "unavailable", projectId: null, servers: [] }),
  setMcpEnabled: async () => ({ status: "unavailable", changed: 0, message: null }),
  mcpContent: async () => ({ status: "unavailable", content: null, verified: false, truncated: false, message: null }),
  forgetMcpApproval: async () => ({ status: "unavailable", changed: 0, message: null }),
});
export const plugins = Object.freeze({
  list: async () => ({ status: "unavailable", projectId: null, plugins: [], omitted: 0, problems: null, globalConfig: null, projectConfig: null, review: null, verification: null }),
  git: async () => ({ status: "unavailable", token: null, candidates: null, review: null, outcomes: null, reason: null, files: null, text: null }),
  image: async () => ({ status: "unavailable", mime: null, data: null, token: null }),
  providerSessions: async () => ({ status: "unavailable", sessions: 0, providers: [] }),
  setEnabled: async () => ({ status: "unavailable", message: null, applied: false }),
  reload: async () => ({ status: "unavailable", message: null, applied: false }),
  create: async () => ({ status: "unavailable", message: null, folder: null, path: null, name: null }),
  delete: async () => ({ status: "unavailable", message: null, applied: false }),
});
// The demo keeps no memory: its page says so, and a session has no mode to choose.
const noMemory = async () => ({ status: "unavailable", errorMessage: null });
const noMemoryBatch = async () => ({ status: "unavailable", succeededCount: 0, failedCount: 0, succeededIds: [], errors: [], errorMessage: null });
export const memory = Object.freeze({
  overview: async () => ({ status: "unavailable", settings: null, spaceId: "personal", spaceEnabled: true, projectKey: null, projectDisabled: false, activeCount: 0, pendingCount: 0,
    trashCount: 0, snapshotLines: 0, snapshotMaxLines: 60, snapshotBytes: 0, snapshotMaxBytes: 6144, snapshotTruncated: false, proposals: [], recentLog: [],
    claudeImportAvailable: false, diagnostics: [] }),
  list: async () => ({ status: "unavailable", items: [], diagnostics: [] }),
  save: async () => ({ status: "unavailable", record: null, errorMessage: null }), acceptPending: async () => ({ status: "unavailable", record: null, errorMessage: null }),
  delete: noMemory, restore: noMemory, rejectPending: noMemory, acceptProposal: noMemory, rejectProposal: noMemory,
  acceptPendingBatch: noMemoryBatch, rejectPendingBatch: noMemoryBatch, deleteBatch: noMemoryBatch, restoreBatch: noMemoryBatch,
  acceptProposalsBatch: noMemoryBatch, rejectProposalsBatch: noMemoryBatch,
  previewPromotion: async () => ({ status: "unavailable", relativeTargetPath: null, sourceRevision: null, targetHashBefore: null, unifiedDiff: null, targetExists: false, errorMessage: null }),
  applyPromotion: async () => ({ status: "unavailable", relativeTargetPath: null, localMemoryMovedToTrash: false, errorMessage: null }),
  consolidateNow: async () => ({ status: "unavailable", proposalsCreated: 0, summary: "" }),
  previewClaudeImport: async () => ({ status: "unavailable", found: false, sourceDirectory: null, candidateCount: 0, importedOrNewCount: 0, duplicateCount: 0, rejectedCount: 0,
    rejectedReasons: [], errorMessage: null }),
  applyClaudeImport: async () => ({ status: "unavailable", found: false, sourceDirectory: null, candidateCount: 0, importedOrNewCount: 0, duplicateCount: 0, rejectedCount: 0,
    rejectedReasons: [], errorMessage: null }),
  saveSettings: async () => ({ status: "unavailable", settings: null, errorMessage: null }),
  getDraftMode: async () => ({ status: "unavailable", requestedMode: "off", effectiveMode: "off", isConfidential: false, isTainted: false, isSandboxed: false, writesPendingOnly: false, projectScopeOnly: false, errorMessage: null }),
  getSessionMode: async () => ({ status: "unavailable", requestedMode: "off", effectiveMode: "off", isConfidential: false, isTainted: false, isSandboxed: false, writesPendingOnly: false, projectScopeOnly: false, errorMessage: null }),
  setSessionMode: async () => ({ status: "unavailable", requestedMode: "off", effectiveMode: "off", isConfidential: false, isTainted: false, isSandboxed: false, writesPendingOnly: false, projectScopeOnly: false, errorMessage: null }),
  forgetSession: async () => ({ status: "unavailable", removedCount: 0, errorMessage: null }),
  releaseUiAutomation: async () => ({ status: "unavailable", releasedCount: 0, errorMessage: null }),
});
export const settingsFiles = Object.freeze({
  list: async () => ({ status: "unavailable", locations: [], platform: null }),
  open: async () => ({ status: "unavailable" }),
  reveal: async () => ({ status: "unavailable" }),
});
// The demo has no reminder worker.
export const reminder = Object.freeze({
  active: async () => ({ status: "unavailable", epoch: "demo", sessions: [] }),
  list: unavailable, detail: unavailable, create: unavailable, save: unavailable, delete: unavailable,
});
// The demo has no project repository: the issue picker reports that there is nothing to look up.
export const gitIssues = Object.freeze({
  search: async () => ({ status: "no_repository", epoch: "demo", provider: null, repository: null, issues: [], message: null }),
});
export const snippets = Object.freeze({
  list: async () => ({ status: "unavailable", items: [], orphanSpaceIds: [] }),
  save: async () => ({ status: "unavailable", snippet: null, displaced: null, message: null }),
  delete: async () => ({ status: "unavailable", snippet: null, displaced: null, message: null }),
  move: async () => ({ status: "unavailable", snippet: null, displaced: null, message: null }),
  watch: async () => (async function* () { })(),
});
export const scenes = Object.freeze({
  list: async () => ({ status: "unavailable", scenesDisabled: false, globalDirectory: null, scenes: [], problems: [] }),
  resolve: async () => ({ status: "unavailable", scenesDisabled: false, global: null, space: null, projectUser: null, projectRepo: null, projectRepoDigest: null, sessionPreview: null, projectRepoApproved: false, message: null }),
  setSelection: async () => ({ status: "unavailable", message: null }),
  setDisabled: async () => ({ status: "unavailable", message: null }),
  approve: async () => ({ status: "unavailable", message: null }),
  shaderSource: async () => ({ status: "unavailable", source: null, sha256: null, message: null }),
  duplicate: async () => ({ status: "unavailable", sceneRef: null, message: null }),
  delete: async () => ({ status: "unavailable", message: null }),
  reveal: async () => ({ status: "unavailable", message: null }),
  capturePreview: async () => ({ status: "unavailable", message: null }),
  reportEffective: async () => ({ status: "unavailable", message: null }),
  watch: async () => (async function* () { })(),
});
