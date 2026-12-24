// An isolated shell for the real Settings pages. Every mutation is recorded here, never sent to a host.
import { desktopShell as baseShell, memory as baseMemory, settings as baseSettings, terminals as baseTerminals } from "./projectFocus.neoastra.mount";
export * from "./projectFocus.neoastra.mount";

export const terminals = { ...baseTerminals, profiles: async () => ({ status: "ok", platform: "linux", build: 0,
  profiles: [{ id: "bash", name: "bash" }, { id: "pwsh", name: "PowerShell" }] }) };
const toolValues = new Map<string, string>();
const reported = new Map<string, string>();
export const settings = {
  ...baseSettings,
  async reportWindow({ values }: { values: { id: string; value: string }[] }) {
    for (const { id, value } of values) reported.set(id, JSON.parse(value));
    return { status: "ok" };
  },
  async otherTools() {
    const folder = JSON.parse(toolValues.get("other_tools.claude.folder") ?? '""');
    return { status: "ok", folders: [
      { id: "claude", origin: folder ? "Setting" : "Variable", folder: folder || "/custom/claude", exists: !folder, error: null },
      { id: "copilot", origin: "Setting", folder: "relative", exists: false, error: "Use an absolute path." },
      { id: "shared", origin: "Default", folder: "/home/user/.agents", exists: true, error: null },
    ] };
  },
  async get({ id }: { id: string }) {
    if (!id.startsWith("other_tools.")) return baseSettings.get();
    return { status: "ok", value: toolValues.get(id) ?? (id.endsWith(".folder") ? '""' : "true") };
  },
  async set({ id, value }: { id: string; value: string | null }) {
    if (!id.startsWith("other_tools.")) return baseSettings.set();
    if (value === null) toolValues.delete(id); else toolValues.set(id, value);
    return { status: "ok", value: toolValues.get(id) ?? (id.endsWith(".folder") ? '""' : "true") };
  },
};

const initial = { status: "ok", platform: "windows", canKeepRunning: true, onClose: "keep", sessionWidth: 80,
  reconnectRemoteControl: true, keepAwake: true, deepLinks: true, reviewPermissions: true, inheritPermissions: false, sessionWidths: [], zoom: 100 };
const preferences = { ...initial, ...JSON.parse(localStorage.getItem("organizationShell") ?? "{}") };
const calls: { kind: string; request: unknown }[] = [];
function save(kind: string, request: unknown, change: object) {
  calls.push({ kind, request }); Object.assign(preferences, change);
  localStorage.setItem("organizationShell", JSON.stringify(preferences));
  return Promise.resolve({ ...preferences });
}
Object.assign(window, { settingsOrganization: { calls, preferences, reported } });
// Memory answers with its settings and nothing remembered: its page shows its two tabs.
export const memory = {
  ...baseMemory,
  overview: async () => ({ status: "ok", settings: { enabled: true, defaultSessionMode: "read_write", indexMaxLines: 60, indexMaxBytes: 6144, autoRecall: false, autoRecallMaxItems: 3, autoExtract: false,
    extractIdleMinutes: 10, extractMinTurns: 2, autoConsolidate: false, consolidateMinHours: 24, consolidateMinSessions: 5, ignoreExternalContext: true, trustedMcpServers: [],
    allowCrossProviderBackground: false, maxBackgroundRunsPerDay: 20 }, spaceId: "personal", spaceEnabled: true, projectKey: null, projectDisabled: false, activeCount: 0, pendingCount: 0, trashCount: 0,
    snapshotLines: 0, snapshotMaxLines: 60, snapshotBytes: 0, snapshotMaxBytes: 6144, snapshotTruncated: false, proposals: [], recentLog: [], claudeImportAvailable: false, diagnostics: [] }),
  list: async () => ({ status: "ok", items: [], diagnostics: [] }),
};
export const desktopShell = {
  ...baseShell,
  preferences: async () => localStorage.getItem("organizationNoShell") === "true" ? { status: "unavailable" } : { ...preferences },
  setSessionWidth: (request: { percent: number }) => save("width", request, { sessionWidth: request.percent }),
  setReconnectRemoteControl: (request: { reconnect: boolean }) => save("remote", request, { reconnectRemoteControl: request.reconnect }),
  setKeepAwake: (request: { keepAwake: boolean }) => save("awake", request, { keepAwake: request.keepAwake }),
  setDeepLinks: (request: { enabled: boolean }) => save("deepLinks", request, { deepLinks: request.enabled }),
  setOnClose: (request: { onClose: string }) => save("close", request, { onClose: request.onClose }),
  setReviewPermissions: (request: { review: boolean }) => save("review", request, { reviewPermissions: request.review }),
  setInheritPermissions: (request: { inherit: boolean }) => save("inherit", request, { inheritPermissions: request.inherit }),
};
