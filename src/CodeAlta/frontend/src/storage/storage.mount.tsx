import { StrictMode, useState } from "react";
import { createRoot } from "react-dom/client";
import { StorageSettings, type StorageMaintenanceSummary, type StorageRetentionSummary } from "./StorageSettings";
import type { StorageApi, StoragePreferences } from "./storage";
import type { SettingsFilesApi } from "../settingsFiles";
import { ShellLanguageContext } from "../shellLanguage";
import { translate, type Locale } from "../localization";
import type { StorageArchivePolicy, StorageScanResponse } from "#neoastra";
import { announceArchivePolicyChange } from "./archivePolicyToast";
import type { SettingsProject } from "../SettingsPage";
import "../charts/charts.css";
import "../worktrees/worktrees.css";
import "../diskUsage/diskUsage.css";
import { DiskUsagePanel } from "../diskUsage/DiskUsagePanel";
import type { DiskUsageApi } from "../diskUsage/diskUsage";
import { measurement as diskMeasurement, spaces } from "../diskUsage/diskUsageFixtures";
import { createDiskUsageHub } from "../diskUsage/diskUsageHub";

type ScanUpdate = Pick<StorageScanResponse, "status" | "snapshot"> & Partial<StorageScanResponse>;
const state = {
  settings: { clearScratchpadOnStartup: true, retentionEnabled: true, retentionAmount: 3, retentionUnit: "months" } as StoragePreferences,
  saves: [] as StoragePreferences[], scans: [] as { signal?: AbortSignal; timeoutMilliseconds?: number; resolve: (value: ScanUpdate) => void; finish: () => void }[],
  saveStatus: "ok", readStatus: "ok", opened: 0,
  /** The measurements the disk usage started. */
  diskUsageScans: 0,
  /** The archive policies of the user's file and of the file of the project, and what the page asked to add or to remove. */
  policies: { Global: [{ labels: ["audit"], automations: [], olderThanDays: 7, keepLast: null, applied: true }], Project: [] } as Record<string, Omit<StorageArchivePolicy, "scope" | "index">[]>,
  policyCalls: [] as { kind: "add" | "remove"; scope: string | null; projectId: string | null; policy: StorageArchivePolicy | null }[],
  policyStatus: "ok",
};
const listedPolicies = (projectId: string | null) => ({ status: "ok", policies: [...state.policies.Global.map((policy, index) => ({ ...policy, scope: "Global", index })),
  ...(projectId ? state.policies.Project.map((policy, index) => ({ ...policy, scope: "Project", index })) : [])] });
const samePolicy = (left: Omit<StorageArchivePolicy, "scope" | "index">, right: StorageArchivePolicy) => JSON.stringify([left.labels, left.automations, left.olderThanDays ?? null, left.keepLast ?? null])
  === JSON.stringify([right.labels, right.automations, right.olderThanDays ?? null, right.keepLast ?? null]);
// The disk usage of the window: the last measurement, and scans that never end.
const diskUsageHub = createDiskUsageHub({
  last: async () => ({ status: "ok", measurement: diskMeasurement(), running: false, current: true }),
  scan: async () => { state.diskUsageScans++; return (async function* () { await new Promise(() => { }); })(); },
  clean: async () => { throw new Error("not played"); },
} as unknown as DiskUsageApi);
// A realistic Windows profile: the paths are long enough to be cut, never to widen the page.
const root = "C:\\Users\\alexandre.mutel.contoso\\AppData\\Roaming\\..\\..\\.alta";
const api: StorageApi = {
  readSettings: async () => ({ status: state.readStatus, rootPath: root, settings: { ...state.settings }, error: state.readStatus === "ok" ? null : "fixture invalid config" }),
  saveSettings: async request => {
    if (!request.settings) throw new Error("fixture requires settings");
    state.saves.push(request.settings);
    if (state.saveStatus === "ok") state.settings = { ...request.settings };
    return { status: state.saveStatus, rootPath: root, settings: { ...state.settings }, error: state.saveStatus === "ok" ? null : "fixture write failure" };
  },
  archivePolicies: async request => listedPolicies(request.projectId ?? null),
  addArchivePolicy: async request => {
    state.policyCalls.push({ kind: "add", scope: request.scope ?? null, projectId: request.projectId ?? null, policy: request.policy ?? null });
    if (state.policyStatus !== "ok" || !request.policy || !request.scope) return { status: state.policyStatus, policies: [] };
    const { scope: _scope, index: _index, ...policy } = request.policy;
    state.policies[request.scope].push(policy);
    return listedPolicies(request.projectId ?? null);
  },
  removeArchivePolicy: async request => {
    state.policyCalls.push({ kind: "remove", scope: request.scope ?? null, projectId: request.projectId ?? null, policy: request.policy ?? null });
    if (state.policyStatus !== "ok" || !request.policy || !request.scope) return { status: state.policyStatus, policies: [] };
    const at = state.policies[request.scope].findIndex(policy => samePolicy(policy, request.policy!));
    if (at >= 0) state.policies[request.scope].splice(at, 1);
    return listedPolicies(request.projectId ?? null);
  },
  scan: async (_request, options) => {
    const updates: StorageScanResponse[] = [];
    let wake: (() => void) | undefined;
    let finished = options?.signal?.aborted ?? false;
    const finish = () => { finished = true; wake?.(); };
    options?.signal?.addEventListener("abort", finish, { once: true });
    state.scans.push({ ...options, resolve: value => { updates.push({ processedFiles: "0", processedDirectories: "0", ...value }); wake?.(); }, finish });
    return (async function* () {
      try {
        while (!finished) {
          if (!updates.length) await new Promise<void>(resolve => { wake = resolve; });
          while (!finished && updates.length) {
            const update = updates.shift()!;
            yield update;
            if (update.status !== "running") return;
          }
        }
      } finally { options?.signal?.removeEventListener("abort", finish); }
    })();
  },
};
const filesApi: SettingsFilesApi = {
  list: async () => ({ status: "ok", platform: "windows", locations: [{ kind: "config", scope: "Global", id: null, path: `${root}\\config.toml`, folder: false, exists: true, canOpen: true, readOnly: false }] }),
  open: async () => ({ status: "ok" }), reveal: async () => ({ status: "ok" }),
};
const sessionLabels = [{ id: "audit", name: "Audit" }, { id: "pr-review", name: "PR review" }];
const automationNames = ["Nightly review"];
// The Settings window's content area: 518 x 484 is what a 900 x 650 main window gives it.
function Fixture() {
  const [shown, setShown] = useState(true);
  const [epoch, setEpoch] = useState<string | null>("fixture");
  const [locale, setLocale] = useState<Locale>("en");
  const [size, setSize] = useState({ width: 518, height: 484 });
  const [maintenance, setMaintenance] = useState<StorageMaintenanceSummary | undefined>({ state: "partial", reasons: ["Fixture: locked scratchpad item was left in place."] });
  const [retention, setRetention] = useState<StorageRetentionSummary | undefined>({ state: "skipped", examined: 0, deleted: 0, skipped: 0, reason: "external_admission_unqualified" });
  const [project, setProject] = useState<SettingsProject>(null);
  const [policiesRevision, setPoliciesRevision] = useState(0);
  // As the window does when the host says an agent changed the archive policies of the user's file.
  const announce = (previous: unknown, value: unknown, who: string | null) => {
    setPoliciesRevision(revision => revision + 1);
    announceArchivePolicyChange({ previous, value, who, labelNames: new Map(sessionLabels.map(label => [label.id, label.name])), t: (key, parameters) => translate(locale, key, parameters),
      api, epoch, onShow: () => state.opened++, onUndone: () => setPoliciesRevision(revision => revision + 1) });
  };
  Object.assign(window, { storageFixture: { state, setShown, setEpoch, setLocale, setSize, setMaintenance, setRetention, setProject, setPoliciesRevision, announce } });
  return <ShellLanguageContext.Provider value={{ locale, choice: locale, setLanguage: value => setLocale(value as Locale) }}>
    <div className="settings-dialog-content" style={{ ...size, overflow: "auto" }}>
      {shown && <StorageSettings epoch={epoch} api={api} filesApi={filesApi} onOpenFile={() => state.opened++} maintenance={maintenance} retention={retention}
        project={project} sessionLabels={sessionLabels} automations={automationNames} policiesRevision={policiesRevision}
        diskUsage={epoch ? <DiskUsagePanel hub={diskUsageHub} epoch={epoch} spaces={spaces}
          onOpenSession={() => { }} /> : undefined} />}
    </div>
  </ShellLanguageContext.Provider>;
}
createRoot(document.getElementById("root")!).render(<StrictMode><Fixture /></StrictMode>);
