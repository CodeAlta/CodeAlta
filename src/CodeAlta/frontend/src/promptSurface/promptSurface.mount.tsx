// Test-owned mount of the production prompt surface: the owned composer with the chrome the window gives it (the
// Workspace chip, the MCP status, the sub-agents at work) against a scripted host. `fixture.split(true)` shows two
// panes side by side, as a split view does.
import { StrictMode, useSyncExternalStore } from "react";
import { createRoot } from "react-dom/client";
import { OwnedSessionPanel } from "../OwnedSessionPanel";
import { ComposerChrome } from "../composerChrome";
import { ComposerStatus } from "../ComposerStatus";
import { createMutationCapability, createOwnedSubmissions } from "../sessionOperations";
import { createSteeringSubmissions } from "../sessionSteering";
import { createCompactionSubmissions } from "../sessionCompaction";
import { createAbortRunSubmissions } from "../sessionAbortRun";
import { createComposerQueue } from "../composerQueue";
import { createRuntimeStateReader } from "../runtimeState";
import { createDraftIndicators } from "../promptDraft";
import { createNextSendSelectionStore } from "../nextSendSelection";
import { SubAgentsChip } from "./SubAgentsChip";
import { WorkspaceChip } from "./WorkspaceChip";
import { createExternalOpener, ExternalOpenerContext } from "../externalEditors/externalEditors";
import { Button } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { ComposerSelectionFields, SendSplitButton } from "../ComposerSurface";
import { ReadOnlyComposer } from "../ReadOnlyComposer";
import { PluginUiContext, noPluginContributions, pluginsChangedEvent, type PluginUiValue } from "../pluginUi";
import { ProviderBrandsContext, type ProviderBrands } from "../ProviderIcon";
import { SpeechContext, type Speech } from "../speech/speech";
import { createFixtureHost, createFixtureMicrophone } from "../speech/speechFixture";
import { useSpeechInstall } from "../speech/useSpeechInstall";
import type { SubSessionAtWork } from "../spaces/spaces";
import type { WorkPlaceApi } from "../worktrees/WorkPlaceChoice";
import type { WorkPlace } from "../worktrees/worktrees";
import type { FolderTarget } from "../worktrees/sessionFolder";
import type { SessionAdmission, SessionRuntimeBackgroundTaskResponse, SessionRuntimeStateResponse } from "#neoastra";

const unavailable = async (): Promise<never> => { throw new Error("The prompt surface fixture does not offer this operation"); };
const epoch = "fixture-epoch";
const runtime = "11111111-1111-4111-8111-111111111111";
let run: string | null = null;
let background: SessionRuntimeBackgroundTaskResponse[] = [];
let operations = 0;
const operationId = () => `22222222-2222-4222-8222-${String(++operations).padStart(12, "0")}`;
const listeners = new Set<() => void>();
let state = { split: false, subAgents: [] as SubSessionAtWork[], draft: false, place: { worktree: false, base: null } as WorkPlace };
const change = (next: Partial<typeof state>) => { state = { ...state, ...next }; listeners.forEach(listener => listener()); };

const submissions = createOwnedSubmissions(async (request): Promise<SessionAdmission> => {
  run = "run-1";
  return { status: "accepted", epoch: request.expectedEpoch, receipt: { kind: "Send", clientRequestId: request.clientRequestId,
    sessionId: request.sessionId, operationId: operationId(), targetOperationId: null, state: "pending", outcome: null, code: null, runId: null } };
}, unavailable);
const shared = {
  epoch, submissions, steering: createSteeringSubmissions(unavailable), queue: createComposerQueue(),
  compaction: createCompactionSubmissions(unavailable), abortRuns: createAbortRunSubmissions(unavailable),
  capability: createMutationCapability(epoch), draftIndicators: createDraftIndicators(), permissionReviewer: null,
  selections: createNextSendSelectionStore(key => localStorage.getItem(key), (key, value) => localStorage.setItem(key, value)),
  runtimeReader: createRuntimeStateReader(async request => ({ status: "ok", hostEpoch: request.expectedHostEpoch, sessionId: request.sessionId,
    entry: { attachmentGeneration: "12", activeRunId: run, isRetiring: false, isTerminated: false, backgroundTasks: background, queueDrainInProgress: false,
      providerId: "fixture-provider", providerKey: "fixture-provider", modelId: null, reasoningEffort: null, agentPromptId: null, pendingAgentPromptId: "default", activity: null },
    runtimeInstanceId: runtime, coordinatorTransitionInProgress: false } satisfies SessionRuntimeStateResponse)),
  onOpenReminders: () => { }, activeReminderCount: 2, onOpenCatalog: () => { },
  archive: { asks: false, run: () => { archives++; } },
};
let archives = 0;
const project = { id: "project-1", name: "CodeAlta", path: "C:\\Users\\alexa\\.alta\\worktrees\\codealta\\mellow-chisel-pz93" };
const readGit = async () => ({ status: "ok", projectId: project.id, branch: "alta/mellow-chisel-pz93", detached: false, insertions: 94, deletions: 32, changedFiles: 7 });
let browserState: Record<string, unknown> | null = {
  commandId: "builtin:browser/command:browser-open",
  activeBrowserId: null,
  activeBrowserName: null,
  defaultBrowserId: "codealta",
  defaultBrowserName: "CodeAlta (built-in)",
  profile: null,
  isOpen: false,
  pageCount: 0,
  tone: null,
  sandboxed: false,
  browsers: [
    { id: "codealta", name: "CodeAlta (built-in)", builtIn: true },
    { id: "chrome", name: "Google Chrome", builtIn: false },
    { id: "edge", name: "Microsoft Edge", builtIn: false },
    { id: "firefox", name: "Firefox", builtIn: false },
  ],
};
const browserCalls: Array<{ commandId: string; sessionId: string | null; argument: string | null }> = [];
const pluginUiValue: PluginUiValue = {
  epoch,
  projectId: project.id,
  contributions: noPluginContributions,
  run: (commandId, pane) => { browserCalls.push({ commandId, sessionId: pane?.sessionId ?? null, argument: pane?.argument ?? null }); },
  runNamed: () => { },
};
const readStatus = async ({ projectId }: { projectId: string | null }) => ({ status: "ok", projectId,
  items: [{ pluginId: "mcp", name: "mcp-status", label: "MCP", text: "1/1 · tools not loaded", tone: "warning", settingsPage: "mcp" }],
  browser: browserState });
// The servers and tools the MCP chip shows: the session uses docs, and could activate web.
const mcpTool = (name: string, description: string, active: boolean, used = false) => ({ name, alias: `mcp__docs__${name}`, title: null, description,
  arguments: [{ name: "query", description: "What to look for" }], enabled: true, active, used });
let searchUsed = false;
const readMcp = async ({ projectId }: { projectId: string | null }) => ({ status: "ok", projectId, enabled: true, omitted: 0, servers: [
  { key: "docs", transport: "stdio", source: ".alta/mcp.json", scope: "project", enabled: true, required: false, activated: true, inUse: true, activeToolCount: 2,
    listedAt: "2026-10-30T09:00:00Z", omittedTools: 0, tools: [mcpTool("fetch", "Fetches a page", true, true), mcpTool("search", "Searches the documentation", true, searchUsed)] },
  { key: "web", transport: "http", source: "mcp.json", scope: "global", enabled: true, required: false, activated: false, inUse: false, activeToolCount: null,
    listedAt: null, omittedTools: 0, tools: [mcpTool("get", "Downloads a page", false)] }] });

// What a new worktree can start from and where it goes.
const placeApi = {
  branches: async () => ({ status: "ok", busy: false, branches: [{ name: "main", current: true, remote: false, worktree: null, worktreeName: null }] }),
  list: async ({ projectId }: { projectId: string }) => ({ status: "ok", projectId, newFolder: "C:\\Users\\alexa\\.alta\\worktrees\\codealta", worktrees: [
    { path: project.path, name: "CodeAlta", branch: "main", head: "abc1234", main: true, project: true, locked: false, missing: false, folder: project.path, busy: false },
    { path: "C:\\code\\CodeAlta4", name: "CodeAlta4", branch: "feature/fleet", head: "def5678", main: false, project: false, locked: false, missing: false, folder: "C:\\code\\CodeAlta4", busy: true },
    { path: "C:\\Users\\alexa\\.alta\\worktrees\\codealta\\gone-heron-1abc", name: "gone-heron-1abc", branch: "alta/gone-heron-1abc", head: null, main: false, project: false, locked: false, missing: true,
      folder: "C:\\Users\\alexa\\.alta\\worktrees\\codealta\\gone-heron-1abc", busy: false },
  ] }),
} as unknown as WorkPlaceApi;

// The checkouts of the repository a session that exists can be sent to, and where it was sent.
const folderApi = {
  branches: placeApi.branches,
  list: async ({ projectId }: { projectId: string }) => ({ status: "ok", projectId, newFolder: "C:\\Users\\alexa\\.alta\\worktrees\\codealta", worktrees: [
    { path: "C:\\code\\CodeAlta", name: "CodeAlta", branch: "main", head: "abc1234", main: true, project: true, locked: false, missing: false, folder: "C:\\code\\CodeAlta", busy: false },
    { path: project.path, name: "mellow-chisel-pz93", branch: "alta/mellow-chisel-pz93", head: "abc1234", main: false, project: false, locked: false, missing: false, folder: project.path, busy: true },
    { path: "C:\\code\\CodeAlta4", name: "CodeAlta4", branch: "feature/fleet", head: "def5678", main: false, project: false, locked: false, missing: false, folder: "C:\\code\\CodeAlta4", busy: false },
  ] }),
} as unknown as WorkPlaceApi;
const folderSwitches: FolderTarget[] = [];
// The sessions the choice of the place of a new session was asked to show.
const sessionsOpened: string[] = [];

// The prompts of the new sessions, kept as the window keeps its local drafts.
const drafts = new Map<string, string>();
const draftListeners = new Set<() => void>();
const draftOptions = <ComposerSelectionFields sessionId="draft" agent={<span />} provider={<span />} model={<span />} reasoning={<span />}
  summary={{ agent: "Default agent", provider: "Claude Code", providerKey: "claude-code", model: "Fixture model", reasoning: "high" }} />;
// The providers of the configuration: the session's is a second account of Claude Code, named in Settings.
const brands: ProviderBrands = new Map([["fixture-provider", { key: "fixture-provider", type: "claude-code", name: "Claude Business" }],
  ["claude-code", { key: "claude-code", type: "claude-code", name: "Claude Code" }]]);;
let starts = 0;
let changesShown = 0, editorsOpened = 0;
// The external editor of a machine that has Visual Studio Code: what the window asks to open is recorded.
const opened: string[] = [];
const stopSubAgentCalls: boolean[] = [];
const externalOpener = createExternalOpener({
  list: async () => ({ status: "ok", platform: "windows", chosen: null, customProgram: null, customArguments: null,
    editors: [{ id: "vscode", name: "Visual Studio Code", program: "Code.exe" }], current: { id: "vscode", name: "Visual Studio Code", program: "Code.exe" } }),
  openFolder: async (target, projectId, sessionId) => { opened.push(`${target} ${projectId} ${sessionId}`); return "ok"; },
  openEntry: async () => "ok", openWorktree: async () => "ok", failed: () => { },
});

// Speech to prompt against a host and a microphone the test plays: the model is in the cache and the microphone was chosen.
const speechHost = createFixtureHost({ installed: ["parakeet-tdt-0.6b-v3"] });
const speechMicrophone = createFixtureMicrophone();

function Pane({ sessionId }: { sessionId: string }) {
  const active = sessionId === "fixture-session";
  // A session in a worktree, or with `fixture.draft(true)` the composer of a session that does not exist yet, whose chip chooses where it will work.
  const chrome = { context: state.draft
      ? <WorkspaceChip epoch={epoch} project={project} read={readGit} branches={false} onShowChanges={() => { }}
        place={{ value: state.place, onChange: place => change({ place }), onOpenSettings: () => { }, api: placeApi,
          // The session the worktree was made for names it in the choice, which leads to it.
          sessionOf: worktree => worktree.name === "CodeAlta4" ? { id: "fleet-session", title: "Pair two machines over the fleet" } : null,
          onOpenSession: id => { sessionsOpened.push(id); } }} />
      : <WorkspaceChip epoch={epoch} project={project} sessionId={sessionId} read={readGit} branches={false}
        worktree={{ path: project.path, name: "mellow-chisel-pz93", missing: false }} onShowChanges={() => { changesShown++; }} onOpenEditor={() => { editorsOpened++; }}
        onOpenTerminal={() => { }} folderSwitch={{ running: run !== null, api: folderApi,
          onSwitch: async target => { folderSwitches.push(target); return { kind: "switched", worktreePath: target.kind === "worktree" ? target.folder : null, branch: null, warnings: [] }; } }} />,
    status: <ComposerStatus epoch={epoch} projectId={project.id} sessionId={sessionId} read={readStatus} readMcp={readMcp} allowBrowser={!state.draft} />,
    subAgents: state.subAgents.length ? <SubAgentsChip sessions={state.subAgents} parentRunning={run !== null} onStopAll={async includeRoot => {
      stopSubAgentCalls.push(includeRoot);
      const count = state.subAgents.length + (includeRoot ? 1 : 0);
      if (includeRoot) run = null;
      change({ subAgents: [] });
      return { kind: "stopped", stoppedCount: count, clearedQueuedPrompts: 0, rootStopped: includeRoot };
    }} /> : undefined };
  // The composer at the bottom of its pane, as in the window.
  return <div className="session-workspace" style={{ flex: "1 1 0", minWidth: 0, alignSelf: "stretch", display: "flex", flexDirection: "column", justifyContent: "flex-end" }}>
    <div className="composer-region"><ComposerChrome.Provider value={chrome}>
      {state.draft
        // The composer of a new session, as the window gives it: its Agent chip, its meters and Start session.
        ? <ReadOnlyComposer key="draft" sessionId={`draft-${sessionId}`} provider="claude-code" draftIndicators={shared.draftIndicators} active={active}
          reason="Draft kept locally. Start a session to send it."
          localDraft={{ read: () => drafts.get(sessionId) ?? "", subscribe: listener => { draftListeners.add(listener); return () => draftListeners.delete(listener); },
            edit: text => { drafts.set(sessionId, text); draftListeners.forEach(listener => listener()); }, options: draftOptions,
            disabled: false, busy: false, submit: () => { starts++; },
            surface: { epoch, onOpenProviders: () => { }, contextTokens: 200_000 },
            action: <SendSplitButton enqueue={false} onEnqueueChange={() => { }} enqueueDisabled>
              <Button intent="primary" icon={<AppIcon name="send" size={16} />} aria-label="Start session" onClick={() => { starts++; }} />
            </SendSplitButton> }} />
        : <OwnedSessionPanel {...shared} key="session" sessionId={sessionId} active={active} infoControl={<button type="button" className="bp6-button bp6-minimal session-info-trigger">Session info</button>}
          liveState={{ kind: "connected", sessionId, hostEpoch: epoch, cleanupBlocked: false, code: null, snapshot: {
            status: "ok", hostEpoch: epoch, sessionId, projectionEpoch: epoch, revision: "1", previousRevision: null, isInitial: false, hasGap: false,
            isClosed: false, isPartial: true, evictedSessions: "0", omittedSessionEvents: "0", session: { sessionId, revision: "1", generationRate: 42.5,
              lifecycle: null, configuration: null, queuedPromptCount: null, statusKind: null, statusMessage: null, text: [], metadataTruncated: false,
              transportTruncated: false, evictedTextItems: "0", unsupportedEvents: "0", toolActivities: [], evictedToolActivities: "0", conversationWait: null } } }}
          usageTarget={{ epoch, sessionId, createdAt: "2026-10-15T09:00:00Z", scope: "project", projectId: project.id, expectedProjectPath: project.path }} />}
    </ComposerChrome.Provider></div>
  </div>;
}

function Fixture() {
  useSyncExternalStore(listener => { listeners.add(listener); return () => listeners.delete(listener); }, () => state);
  const speech = useSpeechInstall(speechHost.api, speechHost.epoch, "en", { microphones: speechMicrophone.microphones, silenceAfter: 300, sendWait: 1_500 });
  fixture.speech = speech;
  return <PluginUiContext.Provider value={pluginUiValue}><SpeechContext.Provider value={speech}><ProviderBrandsContext.Provider value={brands}><ExternalOpenerContext.Provider value={externalOpener}>
    <div id="workspace-shell" className="ide-shell" style={{ display: "flex", gap: 8, alignItems: "flex-end", padding: 8, height: "100vh", boxSizing: "border-box" }}>
      <Pane sessionId="fixture-session" />
      {state.split && <Pane sessionId="fixture-session-2" />}
    </div>
  </ExternalOpenerContext.Provider></ProviderBrandsContext.Provider></SpeechContext.Provider></PluginUiContext.Provider>;
}

const fixture = {
  useSearch() { searchUsed = true; window.dispatchEvent(new Event("focus")); },
  startRun() { run = "run-1"; },
  finishRun() { run = null; },
  /** Ends the run and draws the panes again: what depends on whether the session works shows it idle. */
  idle() { run = null; change({}); },
  background(states: string[]) {
    background = states.map((value, index) => ({ taskId: `job-${index}`, kind: "command", description: `Background command ${index}`,
      toolCallId: null, startedAt: new Date(Date.now() - 5_000).toISOString(), state: value, isJob: true,
      exitCode: null, endedAt: value === "running" ? null : new Date().toISOString() }));
  },
  subAgents(count: number, waiting = 0) {
    change({ subAgents: Array.from({ length: count }, (_, index) => ({ sessionId: `child-${index}`, title: `Sub-agent ${index + 1}`,
      state: index < waiting ? "waiting" as const : "running" as const })) });
  },
  split(value: boolean) { change({ split: value }); },
  /** Shows the composer of a new session, which works in the folder of the project until a worktree is chosen in its chip. */
  draft(value: boolean) { change({ draft: value, place: { worktree: false, base: null } }); },
  /** The sessions opened from the choice of the place of a new session. */
  sessionsOpened: () => [...sessionsOpened],
  /** Speech to prompt: its state, the host (`tell` a download) and the microphone. */
  speech: null as Speech | null, speechHost, speechMicrophone,
  /** How many times the chip opened the changes, the code editor, and what it opened outside. */
  changesShown: () => changesShown, editorsOpened: () => editorsOpened, opened: () => [...opened],
  /** Where the session was sent to work from its Workspace popover. */
  folderSwitches: () => [...folderSwitches],
  /** How many times a new session was started. */
  starts: () => starts,
  /** How many times Archive was chosen in the `⋯` menu. */
  archives: () => archives,
  /** Updates the browser state returned by composerStatus.read and notifies composers. */
  setBrowser(next: Record<string, unknown> | null) { browserState = next; window.dispatchEvent(new Event(pluginsChangedEvent)); },
  /** Browser command invocations made through the merged browser split button. */
  browserCalls: () => [...browserCalls],
  /** Stop-all-sub-agents invocations recorded with their `includeRoot` flag. */
  stopSubAgentCalls: () => [...stopSubAgentCalls],
};
Object.assign(window, { fixture });
createRoot(document.getElementById("app")!).render(<StrictMode><Fixture /></StrictMode>);
