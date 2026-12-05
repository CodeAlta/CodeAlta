// Isolated bridge for the real App, including its plugin provider and selected-scope Explorer rows.
// No native bridge, plugin runtime or user catalog is touched.
import type { CanvasItem, MachineDeleteSessionRequest, MachineDeleteSessionResult, PluginUiWindowButton, PluginUiButtonsRequest, PluginUiButtonsResponse,
  PluginUiInvokeRequest, WorkItemsRequest, WorkItemsListResponse, WorkspaceSnapshot } from "#neoastra";
import { workspace as baseWorkspace, workItems as baseWorkItems } from "./projectFocus.neoastra.mount";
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
    : { status: "ok", settings: null, projects: (request.projectIds ?? []).map(projectId => ({ projectId, plans: [], truncated: false, tags: null, declinedTags: null, tagProposals: null, tasks: [{
      id: "todo", kind: "task", title: "A task to do", summary: null, category: "gap", status: "pending", statusText: null, created: "2026-10-15",
      file: ".alta/tasks/todo.md", proposedBy: null, runner: null, acknowledged: false, runsWith: null, tags: null, shortId: null, updated: null }] })) },
  watch: async (_request: unknown, options: { signal: AbortSignal }) => (async function* () {
    if (!options.signal.aborted) await new Promise<void>(resolve => options.signal.addEventListener("abort", () => resolve(), { once: true }));
  })(),
};
export const workspace = {
  ...baseWorkspace,
  snapshot: async (): Promise<WorkspaceSnapshot> => {
    const snapshot = await baseWorkspace.snapshot();
    const title = localStorage.getItem("remoteFixtureTitle") ?? "Remote work";
    const remote = { ...snapshot.sessions[0], id: "remote", title, fullTitle: title, machineId: "test-machine", machineName: "Test machine", remoteState: "idle" };
    return { ...snapshot, sessions: [...snapshot.sessions, remote, ...["chat-1", "chat-2"].map(id => ({ ...snapshot.sessions[0],
      id, title: id, fullTitle: id, scopeKind: "global", projectId: null, workspacePath: "/fixture/global" }))] };
  },
};
