// Disposable page: the Automations tab with an automation that decides what its runs do without a person, a run of this
// computer and one of another machine that wait for the person, and a try that recorded its calls. Driven by
// automationsPanel.browser.test.ts through `automationsFixture`: what the page asks is recorded.
import { StrictMode, useState } from "react";
import { createRoot } from "react-dom/client";
import type { AutomationItem, AutomationRunItem } from "#neoastra";
import { defaultSpace } from "../spaces/spaces";
import { ShellLanguageContext } from "../shellLanguage";
import { AutomationsPanel } from "./AutomationsPanel";
import type { AutomationsHub, AutomationsState } from "./automationsHub";

document.documentElement.classList.add("bp6-dark");
document.documentElement.dataset.theme = "dark";

const calls: string[] = [];
const item: AutomationItem = {
  id: "0199f4c2-6d1e-7c3a-b5f0-2f9c8e4a1d77", name: "Incident diagnosis", enabled: true, prompt: "Diagnose the incident of the shop.", projectId: null, projectName: null,
  projectFolder: null, space: "removed", storeProjectId: null, file: "C:/Users/me/.alta/config.toml", provider: null, model: null, effort: null, tier: null, agent: null, permissionMode: null,
  reviewBeforeCommit: null, sandbox: null, catchUp: false, triggers: [], problem: null, nextRunAt: null, running: true, lastRun: null, repository: null, watchProblem: null,
  allowed: true, script: null, scriptArguments: null, scriptMode: null, scriptAccess: null, options: null, runsOn: null, runsOnTags: null, maxRuns: null, notify: null, placement: null, publishTo: null,
  autonomy: { allowedTools: ["k8s_get_deployment", "k8s_restart_pod"], maxCallsPerHour: 3, approvalTimeout: 30, onTimeout: "stop", approvers: "oncall", onCall: null,
    tools: [{ name: "k8s_restart_pod", version: "1.4.2", hash: "sha256:3f", bounds: [{ argument: "namespace", values: ["shop"], min: null, max: null },
      { argument: "replicas", values: null, min: 1, max: 5 }], preconditions: [{ tool: "k8s_get_deployment", arguments: ["namespace"], expect: "available" }] }] },
};
const run = (id: string, change: Partial<AutomationRunItem>): AutomationRunItem => ({ id, automationId: item.id, name: item.name, sessionId: null, projectId: null,
  startedAt: new Date(Date.now() - 20 * 60_000).toISOString(), endedAt: null, trigger: "manual", detail: null, status: "running", message: null, machineId: null, reply: null,
  output: null, calls: null, ...change });
let runs: AutomationRunItem[] = [
  run("r-local", { status: "waiting", sessionId: "s1", trigger: "incident_io", detail: "INC-42 Checkout is down" }),
  run("r-remote", { status: "waiting", sessionId: "remote-s", machineId: "mac", trigger: "incident_io", detail: "INC-43 Search is slow" }),
  run("r-try", { status: "completed", trigger: "try", endedAt: new Date().toISOString(),
    calls: ['k8s_get_deployment {"namespace":"shop"}', 'k8s_restart_pod {"namespace":"shop","pod":"api-7-6d9f8c7b5-xk2lp","replicas":3,"reason":"CrashLoopBackOff for 14 minutes"}'] }),
];
const listeners = new Set<() => void>();
let state: AutomationsState = { loaded: true, available: true, paused: false, scanned: true, items: [item], faults: [], runs, upcoming: [] };
const changed = () => { state = { ...state, runs: [...runs] }; for (const listener of listeners) listener(); };
const hub = {
  subscribe: (listener: () => void) => { listeners.add(listener); return () => listeners.delete(listener); },
  getSnapshot: () => state, refresh: async () => { }, connect: () => { },
  runs: async () => runs,
  run: async () => ({ ok: true, run: null }),
  tryRun: async (id: string, index: number) => { calls.push(JSON.stringify({ tryRun: id, index })); return { ok: true, run: null }; },
  // An automation of the team Infra another maintainer gave the build box, until it is taken here to be edited.
  teamAutomations: async () => state.items.some(other => other.id === "nightly") ? []
    : [{ linkId: "link-1", id: "nightly", machineId: "box", machineName: "Build box", name: "Nightly builds", scope: "team:infra", scopeName: "Infra" }],
  openTeamAutomation: async (team: { id: string }) => {
    calls.push(JSON.stringify({ openTeam: team.id }));
    state = { ...state, items: [...state.items, { ...item, id: "nightly", name: "Nightly builds", provider: "gateway", autonomy: null, runsOn: "box", publishTo: "team:infra" }] };
    for (const listener of listeners) listener();
    return { ok: true, id: "nightly", message: null };
  },
  save: async (input: AutomationItem) => { calls.push(JSON.stringify({ space: input.space })); return { ok: true, id: input.id }; },
  scripts: async () => [], triggerTypes: async () => [], publishTargets: async () => [{ scope: "team:infra", name: "Infra" }],
  preview: async () => ({ ok: true, message: null, times: [] }),
  takeOver: async (id: string, runId: string) => {
    calls.push(JSON.stringify({ takeOver: runId }));
    runs = runs.map(other => other.id === runId ? { ...other, status: "running", message: "Taken over by a person." } : other);
    changed();
    return { ok: true, message: null, sessionId: runId === "r-local" ? "s1" : null };
  },
} as unknown as AutomationsHub;

function Fixture() {
  const [width, setWidth] = useState(1600);
  Object.assign(window, { automationsFixture: { calls, setWidth } });
  return <div className="ide-shell" style={{ width, height: "100%" }}>
    <AutomationsPanel hub={hub} spaces={[defaultSpace, { ...defaultSpace, id: "work", name: "Work", isDefault: false }]} projects={[]} sessions={[]} projectId={null} providers={[]} epoch={null} visible
      onActivate={() => { }} onOpenSession={(sessionId) => calls.push(JSON.stringify({ open: sessionId }))} />
  </div>;
}

createRoot(document.getElementById("root")!).render(<StrictMode>
  <ShellLanguageContext.Provider value={{ locale: "en", choice: "en", setLanguage: () => { } }}>
    <Fixture />
  </ShellLanguageContext.Provider>
</StrictMode>);
