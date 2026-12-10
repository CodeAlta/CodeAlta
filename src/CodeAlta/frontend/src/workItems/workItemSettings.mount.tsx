import { StrictMode, useState } from "react";
import { createRoot } from "react-dom/client";
import type { WorkItemsProjectSettingsResponse } from "#neoastra";
import type { SettingsFilesApi } from "../settingsFiles";
import { WorkItemSettings } from "./WorkItemSettings";
import { defaultWorkSettings } from "./workItems";
import type { WorkItemsHub, WorkItemsState } from "./workItemsHub";

type Scenario = Readonly<{ epoch: string | null; sharesGlobalConfig: boolean; rejectProjectSave: boolean }>;

const counts = { filesList: 0, projectSettings: 0, saveProjectSettings: 0 };
const state: WorkItemsState = {
  loaded: true, complete: true, available: true, projects: [], settings: defaultWorkSettings, plansFolders: { p1: ".alta/plans" },
};
let currentScenario: Scenario = { epoch: "epoch-1", sharesGlobalConfig: false, rejectProjectSave: false };

const filesApi: SettingsFilesApi = {
  async list() {
    counts.filesList++;
    return { status: "ok", platform: "windows", locations: [] };
  },
  async open() { return { status: "ok" }; },
  async reveal() { return { status: "ok" }; },
};

const hub = {
  subscribe: () => () => { },
  getSnapshot: () => state,
  connect: () => () => { },
  setProjects: () => { },
  refresh: async () => { },
  read: async () => null,
  act: async () => ({ ok: true, status: "ok", message: null, reason: null, sessionId: null, prompt: null, agentPromptId: null }),
  tagTask: async () => ({ ok: true, status: "ok", message: null, reason: null, sessionId: null, prompt: null, agentPromptId: null }),
  tag: async () => "ok",
  findTagTasks: async () => ({ ok: true, status: "ok", message: null, reason: null, sessionId: null, prompt: null, agentPromptId: null }),
  saveSettings: async () => true,
  saveSettingsDetailed: async () => ({ ok: true, message: null }),
  async projectSettings(): Promise<WorkItemsProjectSettingsResponse> {
    counts.projectSettings++;
    return { status: "ok", effective: ".alta/plans", own: null, inherited: ".alta/plans", source: "default", message: null, sharesGlobalConfig: currentScenario.sharesGlobalConfig };
  },
  async saveProjectSettings(_projectId: string, plansFolder: string | null): Promise<WorkItemsProjectSettingsResponse> {
    counts.saveProjectSettings++;
    if (currentScenario.rejectProjectSave) {
      return { status: "invalid_request", effective: ".alta/plans", own: null, inherited: ".alta/plans", source: "default", message: "Host rejected folder.", sharesGlobalConfig: false };
    }
    return { status: "ok", effective: plansFolder || ".alta/plans", own: plansFolder, inherited: ".alta/plans", source: plansFolder ? "project" : "default", message: null, sharesGlobalConfig: false };
  },
} as unknown as WorkItemsHub;

let setScenarioState: (next: Scenario) => void = () => { };
const fixture = {
  counts: () => ({ ...counts }),
  resetCounts: () => { counts.filesList = 0; counts.projectSettings = 0; counts.saveProjectSettings = 0; },
  setScenario: (next: Scenario) => { currentScenario = next; setScenarioState(next); },
};
Object.assign(window, { workItemSettingsFixture: fixture });

function Page() {
  const [scenario, setScenario] = useState<Scenario>(currentScenario);
  setScenarioState = setScenario;
  return <WorkItemSettings key={`${scenario.epoch ?? "none"}-${scenario.sharesGlobalConfig}`} hub={hub}
    project={{ id: "p1", name: "Alpha" }} epoch={scenario.epoch} filesApi={filesApi} />;
}

createRoot(document.getElementById("root")!).render(<StrictMode><Page /></StrictMode>);
