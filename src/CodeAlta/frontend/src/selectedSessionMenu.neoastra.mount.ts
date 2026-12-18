// Isolated bridge for the real App, including its plugin provider and selected-scope Explorer rows.
// No native bridge, plugin runtime or user catalog is touched.
import type { CanvasItem, MachineDeleteSessionRequest, MachineDeleteSessionResult, PluginUiWindowButton, PluginUiButtonsRequest, PluginUiButtonsResponse,
  PluginUiInvokeRequest, WorkspaceForkSessionRequest, WorkspaceSessionTurnsRequest, SessionRemoteControlRequest, SessionRuntimeStateRequest, WorkItemsRequest, WorkItemsListResponse, WorkspaceSnapshot } from "#neoastra";
import { workspace as baseWorkspace, workItems as baseWorkItems, configuration as baseConfig, sessionOperations as baseOperations, sessionRuntimeState as baseRuntime } from "./projectFocus.neoastra.mount";
import { pluginUi as basePluginUi, canvases as baseCanvases, machines as baseMachines } from "./demo-api";
export * from "./projectFocus.neoastra.mount";
// The code editor of a project reads its files from the demo host.
export { projectFiles, projectGit } from "./demo-api";

const statistics: PluginUiWindowButton = {
  id: "builtin:statistics/statistics-session", pluginKey: "builtin:statistics", pluginId: "statistics", plugin: "Statistics",
  buttonId: "statistics-session", place: "SessionMenu", icon: "chart-column", iconData: null, label: "Statistics of this session",
  commandId: "builtin:statistics/command/statistics-session", canvas: null, canvasScope: null,
  badge: "none", count: 0, tone: "Info", hidden: false, disabled: false, tooltip: null,
};
const board: CanvasItem = { pluginKey: "builtin:fixture", plugin: "Fixture", package: null, id: "board", title: "Board",
  description: null, icon: null, iconData: null, scope: "Session", input: false, actions: 0, describes: false, placement: "Tab" };
const state = {
  reads: [] as PluginUiButtonsRequest[], invoked: [] as PluginUiInvokeRequest[], hold: false,
  pending: [] as { request: PluginUiButtonsRequest; signal?: AbortSignal; resolve: (reply: PluginUiButtonsResponse) => void }[],
  forks: [] as WorkspaceForkSessionRequest[], remoteChanges: [] as SessionRemoteControlRequest[],
  remoteDeletes: [] as MachineDeleteSessionRequest[],
};
Object.assign(window, { selectedMenuFixture: {
  state,
  release(label = "Late Statistics") {
    for (const read of state.pending.splice(0)) read.resolve({ status: "ok", place: read.request.place,
      buttons: [{ ...statistics, label }] });
  },
} });

export const pluginUi = {
  ...basePluginUi,
  buttons: async (request: PluginUiButtonsRequest, options?: { signal?: AbortSignal }): Promise<PluginUiButtonsResponse> => {
    state.reads.push(request);
    if (state.hold && request.place === "SessionMenu") return new Promise(resolve => state.pending.push({ request, signal: options?.signal, resolve }));
    return { status: "ok", place: request.place, buttons: request.place === "SessionMenu" ? [statistics] : [] };
  },
  invokeCommand: async (request: PluginUiInvokeRequest) => { state.invoked.push(request); return { status: "started" }; },
};
export const canvases = {
  ...baseCanvases,
  list: async () => ({ status: "ok", canvases: [board] }),
  watch: async (_request: unknown, options: { signal: AbortSignal }) => (async function* () {
    if (!options.signal.aborted) await new Promise<void>(resolve => options.signal.addEventListener("abort", () => resolve(), { once: true }));
  })(),
};
export const machines = {
  ...baseMachines,
  deleteSession: async (request: MachineDeleteSessionRequest): Promise<MachineDeleteSessionResult> => {
    state.remoteDeletes.push(request);
    return { status: "session_missing", message: null };
  },
};
// With `settingsFixtureWorkTodo` in the local storage, each project has a task to do: the Work items button has its dot.
export const workItems = {
  ...baseWorkItems,
  list: async (request: WorkItemsRequest): Promise<WorkItemsListResponse> => localStorage.getItem("settingsFixtureWorkTodo") !== "true"
    ? await baseWorkItems.list() as WorkItemsListResponse
    : { status: "ok", settings: null, plansFolders: [], projects: (request.projectIds ?? []).map(projectId => ({ projectId, plans: [], truncated: false, tags: null, declinedTags: null, tagProposals: null, tasks: [{
      id: "todo", kind: "task", title: "A task to do", summary: null, category: "gap", status: "pending", statusText: null, created: "2026-10-15",
      file: ".alta/tasks/todo.md", proposedBy: null, runner: null, acknowledged: false, runsWith: null, tags: null, shortId: null, updated: null }] })) },
  watch: async (_request: unknown, options: { signal: AbortSignal }) => (async function* () {
    if (!options.signal.aborted) await new Promise<void>(resolve => options.signal.addEventListener("abort", () => resolve(), { once: true }));
  })(),
};
export const configuration = { snapshot: async () => ({ ...await baseConfig.snapshot(), providerBrands: [{ key: "fork-provider", name: "Claude", type: "claude-code" }] }) };
export const sessionRuntimeState = { ...baseRuntime, current: (request: SessionRuntimeStateRequest) => request.sessionId !== "forked" ? baseRuntime.current()
  : Promise.resolve({ status: "ok", hostEpoch: request.expectedHostEpoch, sessionId: request.sessionId, runtimeInstanceId: request.expectedHostEpoch, coordinatorTransitionInProgress: false, entry: null }) };
export const sessionOperations = { ...baseOperations, setRemoteControl: async (request: SessionRemoteControlRequest) => {
  state.remoteChanges.push(request); return { status: "ok", remoteControl: null };
} };
export const workspace = {
  ...baseWorkspace,
  sessionTurns: async (request: WorkspaceSessionTurnsRequest) => ({ status: "ok", hostEpoch: request.expectedHostEpoch, sessionId: request.sessionId, total: 0, turns: [], activeRunId: null }),
  forkSession: async (request: WorkspaceForkSessionRequest) => {
    state.forks.push(request);
    const id = state.forks.length === 1 ? "forked" : `forked-${state.forks.length}`;
    const title = state.forks.length === 1 ? "Test fork" : `Test fork ${state.forks.length}`;
    return { ...request, hostEpoch: request.expectedHostEpoch, status: "ok", title, forkSessionId: id, turnCount: 0, prompt: null, promptTruncated: false };
  },
  snapshot: async (): Promise<WorkspaceSnapshot> => {
    const snapshot = await baseWorkspace.snapshot();
    const title = localStorage.getItem("remoteFixtureTitle") ?? "Remote work";
    const remote = { ...snapshot.sessions[0], id: "remote", title, fullTitle: title, machineId: "test-machine", machineName: "Test machine", remoteState: "idle" };
    const forks = state.forks.map((request, index) => ({ ...snapshot.sessions[0], id: index === 0 ? "forked" : `forked-${index + 1}`,
      title: index === 0 ? "Test fork" : `Test fork ${index + 1}`, fullTitle: index === 0 ? "Test fork" : `Test fork ${index + 1}`,
      providerKey: "fork-provider", parentSessionId: request.openAsChild ? request.sessionId : null }));
    return { ...snapshot, sessions: [...snapshot.sessions, remote, ...forks, ...["chat-1", "chat-2"].map(id => ({ ...snapshot.sessions[0],
      id, title: id, fullTitle: id, scopeKind: "global", projectId: null, workspacePath: "/fixture/global" }))] };
  },
};
